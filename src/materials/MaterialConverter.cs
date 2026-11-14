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

        // 烘焙阴影投影面（eut2.shadowonly / eut2.fakeshadow）：无纹理、无光照，原版只用于把烘焙阴影
        // 乘进画面。若按通用兜底路径渲染，会在车身内外出现一片片不透明白灰几何（Scania 卡车的
        // shadow-only 网格正是用户看到的“与车身交织的白色物体”）。这里返回全透明材质：网格保留
        // （网格计数/骨骼绑定不受影响），但不产生任何像素。
        if (spec.Family == MaterialFamily.ShadowPass) {
            return new StandardMaterial3D {
                ResourceName = spec.MatPath,
                AlbedoColor = new Color(1f, 1f, 1f, 0f),
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                DisableReceiveShadows = true,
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
        // 多 pass 材质（asmooth / add.env）pass2 跟随 pass1 的队列优先级，避免两 pass 被其它透明物插队。
        if (material.NextPass is ShaderMaterial nextPass) {
            nextPass.RenderPriority = material.RenderPriority;
        }
        return material;
    }

    /// <summary>Families rendered by the lit PBR surface shaders (P1 asmooth / lit decal variants).</summary>
    static bool IsLitSurfaceFamily(MaterialFamily family) => family is MaterialFamily.Surface
        or MaterialFamily.SurfaceCutout or MaterialFamily.SurfaceDiffuse or MaterialFamily.SurfaceEnv;

    /// <summary>
    /// 原版两 pass 的半透明环境反射族（目前只有 <c>bus.dif_opac.add.env</c>，9 个材质）。
    /// 效果名末 token 是 <c>env</c>（光照项而非混合模式），Classifier 会把 Blend 判成 Opaque；
    /// 这里按效果名识别为"半透明族"，不改分类器、不影响其它 <c>add.env</c> 族。
    /// </summary>
    static bool IsOpacEnv(MaterialSpec spec) => spec.Family == MaterialFamily.SurfaceEnv
        && spec.EffectName.Contains("opac", StringComparison.Ordinal)
        && spec.EffectName.Contains("add.env", StringComparison.Ordinal);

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

        // P1e：dif_opac.add.env 的 pass1 是半透明基础色（over），环境项由 NextPass 加法叠加，
        // 不能用不透明 pbr_surface_env，也不能退化成无 env 的 pbr_decal_over。
        if (IsOpacEnv(spec)) {
            return "pbr_surface_alphablend";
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
                // 原版 dif_lum 有 none/add/over 等混合变体：.add 用 depth{write:false}+
                // blend(src_alpha, one)（x_xxxxx_add.rs），不能落到不透明的 pbr_emissive，
                // 否则贴图 α=0 的黑底会被画成不透明黑块（车站地面牌的激活橙色区域）。
                return spec.Blend == MaterialBlend.Add ? "pbr_emissive_add" : "pbr_emissive";
            case MaterialFamily.DecalOver:
                return "pbr_decal_over";
            case MaterialFamily.SurfaceEnv:
                return transparent ? "pbr_decal_over" : "pbr_surface_env";
            case MaterialFamily.SurfaceEnvAlpha:
                // 原版 dif_spec.add.env.over/tintadd 是单 pass 透明 env 面：
                // 受光 PBR + 逐像素 α + EMISSION 里的立方环境项，不能套不透明 pbr_surface_env。
                return "pbr_surface_env_alphablend";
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

        // 原版 dif_spec / dif_spec.add.env：specular 与 env 反射都乘 tex.a
        // （bus.dif_spec arb2.fp：R0.w = tex.a·S；dif_spec_add_env：env·tex.a·cube + tex.a·S）。
        // 建筑的 base 贴图 alpha 正是玻璃/金属区遮罩；只在 Surface / SurfaceEnv 上启用，其余族保持原语义。
        bool useSpecMask = GraphicsSettings.AlphaSpecularMask
            && spec.Family is MaterialFamily.Surface or MaterialFamily.SurfaceEnv;
        material.SetShaderParameter("use_specular_mask", useSpecMask);
        // SurfaceEnv 的三纹理变体（dif_mask.add.spec.add.env）用 texture[1].a 作 spec/env 遮罩；
        // 双纹理变体（building.add.env.day / dif_spec.add.env）没有独立 mask，用 base.a。
        material.SetShaderParameter("use_gloss_specular_mask",
            useSpecMask && spec.Family == MaterialFamily.SurfaceEnv && spec.GlossTobj != null);

        // 平面 UV 的 base 层：普通 tg0/tg1 效果保持 P0 行为；weight2 族的 tg1 只作用于 over 层
        // （原版 arb2_tg1.vp 只重写 texcoord[1]），因此 weight2 的 base 仅在有 tg0 时才启用平面投影。
        bool basePlanar = spec.TwoTexture ? spec.Tg0 : spec.PlanarUv;
        bool planar = GraphicsSettings.UsePlanarUv && basePlanar && spec.Aux0 is { Length: >= 2 };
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
        // pbr_emissive multiplies EMISSION by emission_gain (1× = original dif_lum emissive branch, which
        // outputs the raw texture; the 2× in the original only applies to the lit branch) * emission_energy.
        material.SetShaderParameter("emission_energy",
            spec.Family == MaterialFamily.Emissive ? MaterialGlobals.EmissionEnergyCalibration : 0f);
    }

    static void ApplyFamily(ShaderMaterial material, MaterialSpec spec) {
        switch (spec.Family) {
            case MaterialFamily.Emissive:
                material.SetShaderParameter("emission_gain", 1f);
                material.SetShaderParameter("night_blend", MaterialGlobals.NightBlend);
                break;
            case MaterialFamily.SurfaceEnv:
                if (IsOpacEnv(spec)) {
                    // 原版 dif_opac.add.env：pass1 半透明基础色（over）+ pass2 加法环境反射。
                    ApplyOpacEnvPass1(material, spec);
                    break;
                }
                ApplyLegacyEnvironment(material, spec);
                if (spec.GlossTobj != null) {
                    SetTexture(material, "gloss_texture", spec.GlossTobj);
                }
                // 车漆：paint 效应（如 eut2.dif.spec.add.env.paint / bus.*.paint）按材质的 tint 上色；
                // 没有 tint 时取车辆涂装单元的 base_color（MaterialGlobals.PaintColor），未设置即白色。
                bool usePaint = spec.Paint;
                Vector3 paintColor = Vector3.One;
                if (spec.Paint) {
                    paintColor = spec.Tint is { Length: >= 3 }
                        ? new Vector3(spec.Tint[0], spec.Tint[1], spec.Tint[2])
                        : MaterialGlobals.PaintColor;
                }
                material.SetShaderParameter("use_paint", usePaint);
                material.SetShaderParameter("paint_color", paintColor);
                break;
            case MaterialFamily.SurfaceEnvAlpha:
                ApplySurfaceEnvAlpha(material, spec);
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
                // 单 pass 兜底保留 P0.5 的强高光（glass_tint 现在读 specular_amount）；
                // 挂 pass2 后这个值仍然保留：原版 pass2 的 v.specular 是受光镜面高光（LIT(N·H)·sun.specular），
                // 移植侧由 pass1 的 PBR SPECULAR 承担，pass2 只加环境反射（见 AttachEnvReflectionPass）。
                material.SetShaderParameter("specular_amount", 1f);
                AttachEnvReflectionPass(material, spec);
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
    /// 单 pass 透明 env 族（<c>*.add.env.over</c> / <c>*.add.env.tintadd</c>）。
    /// 原版 state：<c>depth.write=false</c> + <c>blend(src_alpha, one_minus_src_alpha | const_color)</c>；
    /// 着色器：<c>color = 2·D·tex + tex.a·S + f·tex.a·environment·cube(R)</c>，α = COLOR0.a·tex.a。
    /// <para>over 变体的 tint 不参与着色（<c>x_xxxxx_over.rs</c> 只做 over），保持 Diffuse；
    /// tintadd 变体的 tint 是 <c>glBlendColor</c> 的 dst 因子，Godot 没有逐对象 blend constant，
    /// 按约定折进 albedo（把“背景被 tint 着色”近似成“表面被 tint 着色”），属有意取舍。</para>
    /// <para>α 仍取 tex.a：原版 over/tintadd 都不使用 tint_opacity（66 个 tintadd 材质均未写该键），
    /// 因此不会把解析器默认的 0.5 当成真实透明度。</para>
    /// </summary>
    static void ApplySurfaceEnvAlpha(ShaderMaterial material, MaterialSpec spec) {
        bool tintAdd = spec.Blend == MaterialBlend.TintAdd;
        float[]? diffuse = spec.Diffuse;
        float[]? tint = spec.Tint;
        float r = diffuse is { Length: >= 3 } ? diffuse[0] : 1f;
        float g = diffuse is { Length: >= 3 } ? diffuse[1] : 1f;
        float b = diffuse is { Length: >= 3 } ? diffuse[2] : 1f;
        if (tintAdd && tint is { Length: >= 3 }) {
            r *= tint[0];
            g *= tint[1];
            b *= tint[2];
        }
        // 原版 α = COLOR0.a·tex.a；albedo_tint.a 保持 1（tintadd 的 tint_opacity 不是混合 α）。
        material.SetShaderParameter("albedo_tint", new Color(r, g, b, 1f));
        // 原版 S 项本身乘 tex.a；新 shader 把 tex.a 折进 SPECULAR/EMISSION，
        // 再由 ALPHA=COLOR0.a·tex.a 的混合统一乘一次，避免 env/S 比原版亮 (1/tex.a) 倍。
        material.SetShaderParameter("specular_amount", spec.SpecularAmount);

        if (spec.GlossTobj != null) {
            SetTexture(material, "gloss_texture", spec.GlossTobj);
        }

        Cubemap? cube = null;
        if (ShouldUseLegacyEnv(spec)) {
            try {
                cube = CubemapLibrary.Get(spec.ReflectionTobj);
            } catch (Exception e) {
                WarnOnce($"env-alpha-cube-error:{spec.EffectName}",
                    $"MaterialConverter: cubemap for {spec.EffectName} failed ({e.Message}), using Godot reflections (first: {spec.MatPath})");
            }
        }
        material.SetShaderParameter("use_legacy_env", cube != null);
        if (cube != null) {
            material.SetShaderParameter("legacy_reflection", cube);
        }
        material.SetShaderParameter("environment_tint", MaterialGlobals.EnvironmentTint(spec.EnvFactor));
        // 与 P1e pass2 保持同一套玻璃 Fresnel（原版是 (1−N·V)·w+z 的线性形式，这里沿用 pow4 近似）。
        material.SetShaderParameter("fresnel_amount", 0.85f);
        material.SetShaderParameter("fresnel_bias", 0.04f);
        material.SetShaderParameter("env_energy", 1f);
    }

    /// <summary>
    /// P1e：<c>bus.dif_opac.add.env</c> 的 pass1（over + 受光 PBR）。
    /// 原版 pass1：color = 2·v.diffuse·tex·tint.rgb，α = tex.a·tint.a。
    /// 顶点色 gain=2 已承担 2×；这里把 diffuse×tint 合进 <c>albedo_tint.rgb</c>，alpha 用 <c>tint_opacity</c>
    /// （<c>pbr_surface_alphablend</c> 的 ALPHA = tex.a·albedo_tint.a·COLOR.a）。
    /// </summary>
    static void ApplyOpacEnvPass1(ShaderMaterial material, MaterialSpec spec) {
        float[]? diffuse = spec.Diffuse;
        float[]? tint = spec.Tint;
        material.SetShaderParameter("albedo_tint", new Color(
            (diffuse is { Length: >= 3 } ? diffuse[0] : 1f) * (tint is { Length: >= 3 } ? tint[0] : 1f),
            (diffuse is { Length: >= 3 } ? diffuse[1] : 1f) * (tint is { Length: >= 3 } ? tint[1] : 1f),
            (diffuse is { Length: >= 3 } ? diffuse[2] : 1f) * (tint is { Length: >= 3 } ? tint[2] : 1f),
            Math.Clamp(spec.TintOpacity, 0f, 1f)));
        AttachEnvReflectionPass(material, spec);
    }

    /// <summary>
    /// P1e：给两族半透明材质挂 pass2（<c>env_reflection_add</c>，加法环境反射）。
    /// 原版 pass2：color = v.specular + cube(R)·environment·fresnel。
    /// 其中 v.specular 是顶点着色器算出的**受光镜面高光**（LIT(N·H, shininess)·sun.specular），不是材质
    /// 常量，因此这里不传 .mat specular；受光高光由 pass1 的 PBR SPECULAR 承担（pass1 不再清零）。
    /// 反射立方取 <see cref="MaterialSpec.ReflectionTobj"/>（材质 texture_reflection 槽）；
    /// 缺失或立方创建失败时保持单 pass（pass1 的 PBR 高光兜底）并只告警一次。
    /// </summary>
    /// <summary>
    /// 是否让材质采样原版环境立方图。3 段式柱面环境（Bus Driver / Scania 的
    /// <c>vehicle_reflection.tobj</c>）是一张多云的整片天空，暗部按 fresnel 强反射时看起来像
    /// 灰黑“云影”；默认交给 Godot SR/Sky 反射真实场景，<c>BUSDRIVER_LEGACY_ENV=1</c> 才启用。
    /// 真正的 6 面立方图不受影响。
    /// </summary>
    static bool ShouldUseLegacyEnv(MaterialSpec spec) =>
        spec.ReflectionTobj != null &&
        (!DdsTextureFactory.IsCylindricalEnv(spec.ReflectionTobj) || GraphicsSettings.StyleLegacyEnv);

    static void AttachEnvReflectionPass(ShaderMaterial pass1, MaterialSpec spec) {
        Shader? shader = LoadShader("env_reflection_add");
        if (shader == null) {
            WarnOnce("envpass2-shader-missing",
                $"MaterialConverter: shader not found ({ShaderDir}env_reflection_add.gdshader), keeping single pass (first: {spec.MatPath})");
            return;
        }
        Cubemap? cube = null;
        if (ShouldUseLegacyEnv(spec)) {
            try {
                cube = CubemapLibrary.Get(spec.ReflectionTobj);
            } catch (Exception e) {
                // 坏 DDS/面数不一致时 CreateCubemap 一般返回 null；这里兜底异常，避免一个材质打断整批加载。
                WarnOnce($"envpass2-cube-error:{spec.EffectName}",
                    $"MaterialConverter: cubemap for {spec.EffectName} failed ({e.Message}), keeping single pass (first: {spec.MatPath})");
            }
        }
        if (cube == null) {
            // 3 段式环境默认走 SSR 时是**预期**不挂 pass2，不告警；只有“想要却拿不到”才告警。
            if (ShouldUseLegacyEnv(spec)) {
                WarnOnce($"envpass2-no-cube:{spec.EffectName}",
                    $"MaterialConverter: no reflection cubemap for {spec.EffectName}, keeping single pass (first: {spec.MatPath})");
            }
            return;
        }

        var pass2 = new ShaderMaterial {
            ResourceName = $"{spec.MatPath}#env_add",
            Shader = shader,
        };
        pass2.SetShaderParameter("legacy_reflection", cube);
        // 原版 environment 项 = sun_data.environment × 材质 env_factor（见 MaterialGlobals）。
        pass2.SetShaderParameter("env_tint", MaterialGlobals.EnvironmentTint(spec.EnvFactor));
        // 原版 pass2 没有逐材质 fresnel 字段：取统一斜率 0.85 + 电介质 F0 0.04。
        pass2.SetShaderParameter("fresnel_amount", 0.85f);
        pass2.SetShaderParameter("fresnel_bias", 0.04f);
        pass2.SetShaderParameter("env_energy", 1f);
        pass1.NextPass = pass2;
        // pass1 保留 PBR 受光高光（承担原版 pass2 的 v.specular 项）；本 pass 只加环境反射。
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

        // over 层的第二套 UV：原版 tg1 用对象空间位置做平面投影，且只影响 over（base 仍是网格/ tg0 UV）。
        // 工程约定 uv = object_pos.xz / scale，scale 取 aux[1]（缺失回退 aux[0]，再缺省 (1,1)）。
        // 注意这里不跟 GraphicsSettings.UsePlanarUv 开关：该开关只为 tg0 的 base 保留（道路/地形网格已
        // 自带标定 UV）；over 在网格里没有对应 UV，只能按原版平面投影，否则会误用为 base 标定的 UV。
        bool overPlanar = spec.Tg1;
        material.SetShaderParameter("over_use_planar_uv", overPlanar);
        material.SetShaderParameter("over_uv_scale", overPlanar
            ? new Vector2(spec.OverUvScale.X, spec.OverUvScale.Y)
            : Vector2.One);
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
