using System;
using System.Collections.Generic;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>
/// Converts a parsed <see cref="MaterialSpec"/> into a Godot <see cref="ShaderMaterial"/> for the P0/P1
/// material families (see docs/material-shader-contract.md for the uniform interface).
///
/// <para>Data comes from /data: .mat + .tobj + sun_data/sky_data (via <see cref="MaterialGlobals"/>).
/// Godot owns lighting/shadows/SDFGI/SSAO/SSR/sky/tonemap; only original-specific terms
/// (vertex colour normalization, legacy cube reflection, luminance mask, fixed blends) are shader-side.</para>
/// </summary>
public static class MaterialConverter {
    const string ShaderDir = "res://shaders/materials/";

    static readonly Dictionary<string, Shader?> ShaderCache = [];
    static readonly HashSet<string> Warned = [];

    /// <summary>Diagnostics for dev scenes / acceptance reports.</summary>
    public static int CreatedCount { get; private set; }
    public static int FallbackCount { get; private set; }
    public static int ShaderMissingCount { get; private set; }

    public static void ResetDiagnostics() {
        CreatedCount = 0;
        FallbackCount = 0;
        ShaderMissingCount = 0;
    }

    /// <summary>Entry point replacing the old heuristic material factory for the Modern profile.</summary>
    public static Material Create(MatFile mat) {
        return Create(MaterialSpec.FromMat(mat));
    }

    public static Material Create(MaterialSpec spec) {
        // "bus.none"/"dry.none" is a 0-pass effect in the shipped data — it must not render anything.
        if (spec.EffectName == "bus.none" || spec.EffectName == "dry.none" || spec.EffectName.EndsWith(".none")) {
            return new StandardMaterial3D {
                ResourceName = spec.MatPath,
                AlbedoColor = new Color(1f, 1f, 1f, 0f),
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            };
        }

        string? shaderName = SelectShader(spec);
        if (shaderName == null) {
            FallbackCount++;
            return CreateFallback(spec);
        }
        Shader? shader = LoadShader(shaderName);
        if (shader == null) {
            ShaderMissingCount++;
            FallbackCount++;
            WarnOnce($"shader-missing:{shaderName}", $"MaterialConverter: shader not found ({ShaderDir}{shaderName}.gdshader), falling back for {spec.MatPath}");
            return CreateFallback(spec);
        }

        CreatedCount++;
        var material = new ShaderMaterial {
            ResourceName = spec.MatPath,
            Shader = shader,
        };
        ApplyCommon(material, spec);
        ApplyFamily(material, spec);
        if (shaderName == "pbr_weight2") {
            ApplyMultiTexture(material, spec);
        }
        ApplyPriority(material, spec);
        ApplyAlphaSmooth(material, spec);
        return material;
    }

    /// <summary>Families rendered by the lit PBR surface shaders (P1 asmooth / lit decal variants).</summary>
    static bool IsLitSurfaceFamily(MaterialFamily family) => family is MaterialFamily.Surface
        or MaterialFamily.SurfaceCutout or MaterialFamily.SurfaceDiffuse or MaterialFamily.SurfaceEnv;

    static string? SelectShader(MaterialSpec spec) {
        // P1 (contract §4.5): two/three-texture weight/over/mask families. The classifier only sets
        // TwoTexture on the lit dif families, so this rule does not shadow any P0 family branch.
        if (spec.TwoTexture && spec.MultiTexture != MultiTextureMode.None) {
            return "pbr_weight2";
        }

        // P1 (contract §4.5): lit decal blend variants. Restricted to the lit surface families so
        // unlit dry decals (e.g. dry.vcol.tex.fog.decal.add -> unlit_add) keep their P0 mapping.
        if (spec.Decal && IsLitSurfaceFamily(spec.Family)) {
            if (spec.Blend == MaterialBlend.Add) {
                return "pbr_decal_add";
            }
            if (spec.Blend == MaterialBlend.Multiply) {
                return "pbr_decal_mult";
            }
        }

        bool transparent = spec.Blend is MaterialBlend.Over or MaterialBlend.Add
            or MaterialBlend.Multiply or MaterialBlend.Subtract or MaterialBlend.TintAdd;
        switch (spec.Family) {
            case MaterialFamily.Water:
                return "water";
            case MaterialFamily.Glass:
                return "glass_tint";
            case MaterialFamily.UnlitAdd:
                return "unlit_add";
            case MaterialFamily.UnlitShadowSub:
                return "unlit_shadow_sub";
            case MaterialFamily.UnlitSign:
                return "unlit_vcol_tex";
            case MaterialFamily.UnlitLight:
                return "unlit_light";
            case MaterialFamily.Emissive:
                return "pbr_emissive";
            case MaterialFamily.DecalOver:
                return "pbr_decal_over";
            case MaterialFamily.SurfaceEnv:
                return transparent ? "pbr_decal_over" : "pbr_surface_env";
            case MaterialFamily.SurfaceCutout:
                return transparent ? "pbr_decal_over" : "pbr_surface_cutout";
            case MaterialFamily.Surface:
                return transparent ? "pbr_decal_over" : "pbr_surface";
            case MaterialFamily.SurfaceDiffuse:
                return transparent ? "pbr_decal_over" : "pbr_surface_diffuse";
            default:
                return spec.BaseTobj?.ImageData != null ? "pbr_surface_diffuse" : null;
        }
    }

    static void ApplyCommon(ShaderMaterial material, MaterialSpec spec) {
        SetTexture(material, "albedo_texture", spec.BaseTobj);

        float[]? diffuse = spec.Diffuse;
        var albedo = new Color(
            diffuse is { Length: >= 3 } ? diffuse[0] : 1f,
            diffuse is { Length: >= 3 } ? diffuse[1] : 1f,
            diffuse is { Length: >= 3 } ? diffuse[2] : 1f,
            1f);
        material.SetShaderParameter("albedo_tint", albedo);

        material.SetShaderParameter("use_vertex_color", GraphicsSettings.UseVertexColor);
        material.SetShaderParameter("vertex_color_gain", spec.VertexColorGain);
        material.SetShaderParameter("use_alpha_cutout", spec.AlphaTest);
        material.SetShaderParameter("alpha_scissor", spec.AlphaRef > 0f ? spec.AlphaRef : 0.05f);
        material.SetShaderParameter("use_depth_bias", spec.Decal);
        material.SetShaderParameter("depth_bias", 0.002f);

        bool planar = GraphicsSettings.UsePlanarUv && spec.PlanarUv && spec.Aux0 is { Length: >= 2 };
        material.SetShaderParameter("use_planar_uv", planar);
        material.SetShaderParameter("uv_scale", planar
            ? new Vector2(MathF.Max(spec.Aux0![0], 1e-4f), MathF.Max(spec.Aux0[1], 1e-4f))
            : Vector2.One);

        material.SetShaderParameter("roughness", spec.Roughness);

        // Original specular colour is a light multiplier; in PBR it becomes a dielectric F0 scale.
        // The add.env family often has specular = 0 while still being reflective (reflection comes from
        // the environment term), so keep a usable dielectric highlight there.
        float specular = spec.SpecularAmount;
        if (spec.Family == MaterialFamily.SurfaceEnv && specular < 0.02f) {
            specular = 0.5f;
        }
        material.SetShaderParameter("specular_amount", specular);
        material.SetShaderParameter("metallic", 0f);
        // pbr_emissive multiplies EMISSION by emission_gain (2× original term) * emission_energy (global calibration).
        material.SetShaderParameter("emission_energy",
            spec.Family == MaterialFamily.Emissive ? MaterialGlobals.EmissionEnergyCalibration : 0f);
    }

    static void ApplyFamily(ShaderMaterial material, MaterialSpec spec) {
        switch (spec.Family) {
            case MaterialFamily.Emissive:
                material.SetShaderParameter("emission_gain", 2f);
                material.SetShaderParameter("night_blend", MaterialGlobals.NightBlend);
                break;
            case MaterialFamily.SurfaceEnv:
                ApplyLegacyEnvironment(material, spec);
                if (spec.GlossTobj != null) {
                    SetTexture(material, "gloss_texture", spec.GlossTobj);
                }
                bool usePaint = spec.Paint && spec.Tint is { Length: >= 3 };
                material.SetShaderParameter("use_paint", usePaint);
                material.SetShaderParameter("paint_color", usePaint
                    ? new Vector3(spec.Tint![0], spec.Tint[1], spec.Tint[2])
                    : Vector3.One);
                break;
            case MaterialFamily.Water:
                ApplyWater(material, spec);
                break;
            case MaterialFamily.Glass:
                float[]? tint = spec.Tint;
                var tintColor = new Color(
                    tint is { Length: >= 3 } ? tint[0] : 1f,
                    tint is { Length: >= 3 } ? tint[1] : 1f,
                    tint is { Length: >= 3 } ? tint[2] : 1f,
                    1f);
                material.SetShaderParameter("tint_color", tintColor);
                material.SetShaderParameter("tint_opacity", spec.TintOpacity);
                break;
            case MaterialFamily.UnlitAdd:
                material.SetShaderParameter("hdr_gain", 1f);
                break;
            case MaterialFamily.UnlitLight:
                // Original light cone: untextured vertex colour, dst' = 2·src·dst (light.mult).
                material.SetShaderParameter("hdr_gain", 2f);
                break;
            case MaterialFamily.UnlitSign:
            case MaterialFamily.UnlitShadowSub:
                // Vertex colour carries the shipped light/sign colour; keep a neutral albedo tint.
                material.SetShaderParameter("albedo_tint", Colors.White);
                break;
        }
    }

    /// <summary>
    /// P1 two/three-texture mixing for <c>pbr_weight2</c> (contract §4.1): mode 0 = vertex alpha,
    /// 1 = over alpha, 2 = mask alpha; over/mask come from the classification's resolved slots.
    /// </summary>
    static void ApplyMultiTexture(ShaderMaterial material, MaterialSpec spec) {
        int mode = spec.MultiTexture switch {
            MultiTextureMode.VertexAlpha => 0,
            MultiTextureMode.OverAlpha => 1,
            MultiTextureMode.MaskAlpha => 2,
            _ => 0,
        };
        material.SetShaderParameter("multi_texture_mode", mode);

        SetTexture(material, "over_texture", spec.OverTobj);
        SetTexture(material, "mask_texture", spec.MaskTobj);
        material.SetShaderParameter("use_over_texture", spec.OverTobj?.ImageData != null);
        material.SetShaderParameter("use_mask_texture", spec.MaskTobj?.ImageData != null);
    }

    /// <summary>
    /// P1 asmooth two-pass (contract §4.5): opaque pass1 with a 0.9 scissor writes depth, pass2 is the
    /// same material alpha-blended with a 0.05 scissor to soften the cutout edge. Only the lit surface
    /// families are affected; a missing pass shader keeps the single-pass P0 material.
    /// </summary>
    static void ApplyAlphaSmooth(ShaderMaterial pass1, MaterialSpec spec) {
        if (!spec.AlphaSmooth || !IsLitSurfaceFamily(spec.Family)) {
            return;
        }
        Shader? cutout = LoadShader("pbr_surface_cutout");
        Shader? alphablend = LoadShader("pbr_surface_alphablend");
        if (cutout == null || alphablend == null) {
            string missing = cutout == null ? "pbr_surface_cutout" : "pbr_surface_alphablend";
            WarnOnce($"asmooth-missing:{missing}",
                $"MaterialConverter: {missing} not found, keeping single pass for asmooth (first: {spec.MatPath})");
            return;
        }

        pass1.Shader = cutout;
        pass1.SetShaderParameter("use_alpha_cutout", true);
        pass1.SetShaderParameter("alpha_scissor", 0.9f);

        var pass2 = new ShaderMaterial {
            ResourceName = $"{spec.MatPath}#asmooth",
            Shader = alphablend,
        };
        // Same common uniforms and albedo texture as pass1; the alphablend family has no extra uniforms.
        ApplyCommon(pass2, spec);
        pass2.SetShaderParameter("use_alpha_cutout", true);
        pass2.SetShaderParameter("alpha_scissor", 0.05f);
        pass2.RenderPriority = pass1.RenderPriority;
        pass1.NextPass = pass2;
    }

    /// <summary>Optional additive legacy reflection: constant environment colour × shipped cubemap.</summary>
    static void ApplyLegacyEnvironment(ShaderMaterial material, MaterialSpec spec) {
        Cubemap? cube = null;
        if (GraphicsSettings.StyleLegacyEnv && spec.ReflectionTobj != null) {
            cube = CubemapLibrary.Get(spec.ReflectionTobj);
        }
        material.SetShaderParameter("use_legacy_env", cube != null);
        if (cube != null) {
            material.SetShaderParameter("legacy_reflection", cube);
        }
        material.SetShaderParameter("environment_tint", MaterialGlobals.EnvironmentTint(spec.EnvFactor));
        material.SetShaderParameter("fresnel_scale", 0.5f);
        material.SetShaderParameter("fresnel_bias", 0.05f);
    }

    /// <summary>
    /// The shipped base copy is missing <c>/procedural/water_noise.tobj</c>, so water would be a perfectly
    /// flat mirror. Generate a tileable procedural normal map (sum of directional sine waves) instead,
    /// keeping the original "normal-perturbed water" look.
    /// </summary>
    static Texture2D? _proceduralWaterNormal;

    static Texture2D ProceduralWaterNormal() {
        if (_proceduralWaterNormal != null) {
            return _proceduralWaterNormal;
        }
        const int size = 256;
        // Integer wave numbers keep the height field tileable.
        (float kx, float ky, float amplitude, float phase)[] waves = [
            (1f, 3f, 0.55f, 0.0f),
            (2f, -1f, 0.35f, 1.7f),
            (4f, 2f, 0.20f, 3.1f),
            (-3f, 5f, 0.12f, 4.4f),
            (6f, -4f, 0.08f, 0.9f),
        ];
        var data = new byte[size * size * 4];
        for (int y = 0; y < size; y++) {
            for (int x = 0; x < size; x++) {
                float dx = 0f;
                float dy = 0f;
                foreach (var wave in waves) {
                    float u = 2f * MathF.PI * (wave.kx * x / size + wave.ky * y / size) + wave.phase;
                    float derivative = wave.amplitude * MathF.Cos(u) * 2f * MathF.PI / size;
                    dx += derivative * wave.kx;
                    dy += derivative * wave.ky;
                }
                // Tangent-space normal from the height gradient (scale keeps the normal roughly unit).
                const float strength = 6f;
                var normal = new Vector3(-dx * strength, -dy * strength, 1f).Normalized();
                int index = (y * size + x) * 4;
                data[index + 0] = (byte)Mathf.Clamp(MathF.Round((normal.X * 0.5f + 0.5f) * 255f), 0f, 255f);
                data[index + 1] = (byte)Mathf.Clamp(MathF.Round((normal.Y * 0.5f + 0.5f) * 255f), 0f, 255f);
                data[index + 2] = (byte)Mathf.Clamp(MathF.Round((normal.Z * 0.5f + 0.5f) * 255f), 0f, 255f);
                data[index + 3] = 255;
            }
        }
        // CreateFromData with mipmaps=true expects the full mip chain, so create the base level and
        // generate the chain explicitly afterwards.
        Image image = Image.CreateFromData(size, size, false, Image.Format.Rgba8, data);
        image.GenerateMipmaps();
        _proceduralWaterNormal = ImageTexture.CreateFromImage(image);
        _proceduralWaterNormal.ResourceName = "procedural_water_normal";
        return _proceduralWaterNormal;
    }

    static void ApplyWater(ShaderMaterial material, MaterialSpec spec) {
        // The shipped /procedural/water_noise.tobj is absent from this base copy; use the procedural fallback.
        Texture2D? normal = spec.NormalTobj?.ImageData != null
            ? DdsTextureFactory.CreateTexture(spec.NormalTobj.ImageData, spec.NormalTobj.tobjPath)
            : null;
        material.SetShaderParameter("water_normal", normal ?? ProceduralWaterNormal());

        float[]? waterColor = spec.Aux2;
        float[]? horizon = spec.Aux3;
        material.SetShaderParameter("water_color", waterColor is { Length: >= 3 }
            ? new Vector3(waterColor[0], waterColor[1], waterColor[2])
            : new Vector3(0.2f, 0.4f, 0.3f));
        material.SetShaderParameter("horizon_color", horizon is { Length: >= 3 }
            ? new Vector3(horizon[0], horizon[1], horizon[2])
            : new Vector3(0.8f, 1.0f, 1.0f));

        float near = 100f;
        float far = 1700f;
        if (spec.Aux1 is { Length: >= 2 }) {
            near = spec.Aux1[0];
            far = MathF.Max(spec.Aux1[1], near + 1f);
        }
        material.SetShaderParameter("near_far", new Vector2(near, far));

        material.SetShaderParameter("water_uv_scale", spec.Aux0 is { Length: >= 2 }
            ? new Vector2(MathF.Max(spec.Aux0[0], 1e-4f), MathF.Max(spec.Aux0[1], 1e-4f))
            : new Vector2(100f, 100f));
        material.SetShaderParameter("normal_strength", GraphicsSettings.WaterNormalStrength);
        material.SetShaderParameter("flow_speed", GraphicsSettings.WaterFlowSpeed);
        material.SetShaderParameter("water_roughness", 0.12f);

        ApplyLegacyEnvironment(material, spec);
    }

    static void ApplyPriority(Material material, MaterialSpec spec) {
        // queue_bias (decal/projection) is a small integer; scale it into Godot's -128..127 range.
        int priority = Math.Clamp(spec.QueueBias * 4, -128, 127);
        if (spec.Decal && priority == 0) {
            priority = 1;
        }
        material.RenderPriority = priority;
    }

    static void SetTexture(ShaderMaterial material, string parameter, TobjFile? tobj) {
        if (tobj?.ImageData == null) {
            return;
        }
        Texture2D? texture = DdsTextureFactory.CreateTexture(tobj.ImageData, tobj.tobjPath);
        if (texture != null) {
            material.SetShaderParameter(parameter, texture);
        }
    }

    static Shader? LoadShader(string name) {
        if (ShaderCache.TryGetValue(name, out Shader? cached)) {
            return cached;
        }
        Shader? shader = GD.Load<Shader>($"{ShaderDir}{name}.gdshader");
        ShaderCache[name] = shader;
        return shader;
    }

    static Material CreateFallback(MaterialSpec spec) {
        WarnOnce($"fallback:{spec.ShaderName}:{spec.Family}",
            $"MaterialConverter: fallback for '{spec.ShaderName}' (family={spec.Family}, mat={spec.MatPath})");
        Texture2D? texture = spec.BaseTobj?.ImageData != null
            ? DdsTextureFactory.CreateTexture(spec.BaseTobj.ImageData, spec.BaseTobj.tobjPath)
            : null;

        if (texture == null) {
            return new StandardMaterial3D {
                ResourceName = spec.MatPath,
                // StandardMaterial3D 的 Color 参数按 sRGB 上传；预编码保持 0.6 的线性目标值。
                AlbedoColor = new Color(0.6f, 0.6f, 0.6f).LinearToSrgb(),
                Roughness = 0.85f,
            };
        }

        var material = new StandardMaterial3D {
            ResourceName = spec.MatPath,
            AlbedoTexture = texture,
            Roughness = spec.Roughness,
        };
        if (spec.AlphaTest) {
            material.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            material.AlphaScissorThreshold = spec.AlphaRef > 0f ? spec.AlphaRef : 0.05f;
        }
        if (spec.Family == MaterialFamily.Emissive) {
            material.EmissionEnabled = true;
            material.EmissionTexture = texture;
            material.EmissionEnergyMultiplier = 2f;
        }
        if (spec.Family is MaterialFamily.UnlitSign or MaterialFamily.UnlitAdd or MaterialFamily.UnlitShadowSub) {
            material.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
        }
        if (spec.Decal) {
            material.RenderPriority = Math.Clamp(spec.QueueBias * 4, -128, 127);
        }
        return material;
    }

    static void WarnOnce(string key, string message) {
        if (Warned.Add(key)) {
            GD.PushWarning(message);
        }
    }
}
