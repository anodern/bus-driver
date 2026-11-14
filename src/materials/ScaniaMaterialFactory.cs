using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;
using System;

namespace BusDriver;

/// <summary>
/// SCS <c>eut2</c> 材质移植入口（Scania Truck Driving Simulator 2012 / ETS2 早期数据包）。
///
/// <para><b>为什么单独一条路径：</b>bus 族着色器是按 Bus Driver 2007 的 <c>bus.*</c> 效果名与公式
/// （<c>2·D·tex + tex.a·S + f·tex.a·environment·cube</c>）调的；Scania 的 automat 是 <c>eut2.*</c>
/// 前 PBR 模型：逐材质 <c>specular</c> 颜色、<c>shininess</c>、<c>env_factor</c>、<c>add_ambient</c>、
/// <c>tint</c>，漫反射没有蓝色通道遮罩。直接复用 bus 族会把 <c>specular 0.0893</c> 的徽标做成全反射、
/// 把 <c>env_factor 0.073</c> 的车漆反射放大 10 倍以上，所以受光表面走
/// <c>shaders/materials/scs_eut2_surface.gdshader</c>。</para>
///
/// <para><b>复用而非重写的部分：</b>玻璃（<c>eut2.glass</c>）、叠加贴花（<c>eut2.dif.spec.decal.over</c>）、
/// 自发光（<c>eut2.dif.lum</c>）与阴影投影面（<c>eut2.shadowonly</c>/<c>eut2.fakeshadow</c>）的分类
/// 与着色器链在 <see cref="MaterialConverter"/> 里已经和 Bus Driver 数据一起验证过，这里只转发；
/// 差异见 <c>docs/scs-shader-port.md</c>。</para>
///
/// <para><b>A/B 开关：</b><c>BUSDRIVER_SCANIA_EUT2=0</c> 关闭本工厂，回落到原 bus 族转换器，
/// 用于对比截图与回归（默认开启）。</para>
/// </summary>
public static class ScaniaMaterialFactory {
    public const string ShaderPath = "res://shaders/materials/scs_eut2_surface.gdshader";

    static bool _enabled = true;
    static bool _initialized;
    static Shader? _shader;

    /// <summary>本次运行已用 eut2 表面着色器创建的材质数（诊断用）。</summary>
    public static int SurfaceCount { get; private set; }
    /// <summary>转发给 <see cref="MaterialConverter"/> 的玻璃材质数。</summary>
    public static int GlassCount { get; private set; }
    /// <summary>转发给 <see cref="MaterialConverter"/> 的贴花材质数。</summary>
    public static int DecalCount { get; private set; }
    /// <summary>转发给 <see cref="MaterialConverter"/> 的自发光材质数。</summary>
    public static int EmissiveCount { get; private set; }
    /// <summary>转发给 <see cref="MaterialConverter"/> 的阴影投影面数（可渲染但全透明）。</summary>
    public static int ShadowCount { get; private set; }
    /// <summary>eut2 表面材质缺贴图/立方图或着色器缺失而回落 bus 族的次数。</summary>
    public static int FallbackCount { get; private set; }

    public static bool Enabled {
        get {
            EnsureInitialized();
            return _enabled;
        }
    }

    static bool _forceForAll;
    static bool _forceInitialized;

    /// <summary>
    /// 实验开关：<c>BUSDRIVER_SCANIA_EUT2_FOR_ALL=1</c> 时把<strong>所有</strong>受光表面材质
    /// （包括 Bus Driver 的 <c>bus.*</c>）也交给本工厂的 <c>scs_eut2_surface</c> 着色器，
    /// 用来回答"bus 车辆改用 Scania 着色器能否正常渲染"，默认关闭。
    /// </summary>
    public static bool ForceForAllEnabled {
        get {
            if (_forceInitialized) {
                return _forceForAll;
            }
            _forceInitialized = true;
            string? raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_SCANIA_EUT2_FOR_ALL");
            _forceForAll = raw is "1" or "true" or "True" or "on" or "ON";
            return _forceForAll;
        }
    }

    static void EnsureInitialized() {
        if (_initialized) {
            return;
        }
        _initialized = true;
        string? raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_SCANIA_EUT2");
        if (raw is "0" or "false" or "False" or "off" or "OFF") {
            _enabled = false;
        }
    }

    public static void ResetCounters() {
        SurfaceCount = 0;
        GlassCount = 0;
        DecalCount = 0;
        EmissiveCount = 0;
        ShadowCount = 0;
        FallbackCount = 0;
    }

    /// <summary>诊断摘要（dev 场景日志/自检使用）。</summary>
    public static string Describe() =>
        $"eut2 surface={SurfaceCount} glass={GlassCount} decal={DecalCount} emissive={EmissiveCount} " +
        $"shadow={ShadowCount} fallback={FallbackCount} enabled={Enabled}";

    /// <summary>
    /// 尝试用 Scania/SCS <c>eut2</c> 材质链创建材质。返回 false 表示"不是 eut2、或用例应交回
    /// <see cref="MaterialConverter"/> 处理"，调用方随后走原逻辑。
    /// </summary>
    public static bool TryCreate(MatFile mat, out Material? material) =>
        TryCreateCore(mat, allowAnyEffect: false, out material);

    /// <summary>实验入口：任意 effect 名都尝试用 Scania 受光表面着色器（见 <see cref="ForceForAllEnabled"/>）。</summary>
    public static bool TryCreateForAnyEffect(MatFile mat, out Material? material) =>
        TryCreateCore(mat, allowAnyEffect: true, out material);

    static bool TryCreateCore(MatFile mat, bool allowAnyEffect, out Material? material) {
        material = null;
        EnsureInitialized();
        if (!_enabled) {
            return false;
        }

        string effect = mat.shader ?? string.Empty;
        if (!allowAnyEffect && !effect.StartsWith("eut2.", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        MaterialSpec spec;
        try {
            spec = MaterialSpec.FromMat(mat);
        } catch (Exception e) {
            CoreLog.Warn($"[material] eut2 spec failed ({mat.matPath}): {e.Message}");
            FallbackCount++;
            return false;
        }

        // 玻璃/贴花/自发光/阴影面复用已移植的 bus 族着色器（编译与数据验证都在那条链上）。
        switch (spec.Family) {
            case MaterialFamily.ShadowPass:
                material = MaterialConverter.Create(spec);
                ShadowCount++;
                return true;
            case MaterialFamily.Glass:
                material = MaterialConverter.Create(spec);
                GlassCount++;
                return true;
            case MaterialFamily.DecalOver:
                material = MaterialConverter.Create(spec);
                DecalCount++;
                return true;
            case MaterialFamily.Emissive:
                material = MaterialConverter.Create(spec);
                EmissiveCount++;
                return true;
            case MaterialFamily.Surface:
            case MaterialFamily.SurfaceCutout:
            case MaterialFamily.SurfaceDiffuse:
            case MaterialFamily.SurfaceEnv:
                break; // 本工厂的受光表面族（SurfaceEnv = add.env / paint / nofresnel）
            default:
                // SurfaceEnv*/Unlit*/Water：保持原转换器（含半透明 blend 语义）。
                return false;
        }

        if (spec.BaseTobj?.ImageData == null) {
            // 无贴图的 eut2 表面：bus 族会走中性 PBR 兜底，这里保持一致。
            FallbackCount++;
            return false;
        }

        Shader? shader = LoadSurfaceShader();
        if (shader == null) {
            FallbackCount++;
            return false;
        }

        Texture2D? albedo = DdsTextureFactory.CreateTexture(spec.BaseTobj.ImageData, spec.BaseTobj.tobjPath);
        if (albedo == null) {
            FallbackCount++;
            return false;
        }

        var result = new ShaderMaterial {
            ResourceName = spec.MatPath,
            Shader = shader,
        };

        float[]? diffuse = spec.Diffuse;
        var albedoTint = new Color(
            diffuse is { Length: >= 3 } ? diffuse[0] : 1f,
            diffuse is { Length: >= 3 } ? diffuse[1] : 1f,
            diffuse is { Length: >= 3 } ? diffuse[2] : 1f,
            1f);
        bool paint = spec.Paint;
        Vector3 paintColor = Vector3.One;
        if (paint) {
            paintColor = spec.Tint is { Length: >= 3 }
                ? new Vector3(spec.Tint[0], spec.Tint[1], spec.Tint[2])
                : MaterialGlobals.PaintColor;
        }

        // 环境反射：Scania 的 add.env 族自带 /material/environment/vehicle_reflection.tobj
        // （6×256² DXT1 立方图），env_factor 逐材质给出强度（0.073 车漆 .. 3.0 玻璃）。
        bool wantsEnv = spec.EffectName.Contains("add.env", StringComparison.Ordinal)
            || spec.EffectName.Contains(".env", StringComparison.Ordinal);
        Cubemap? cube = null;
        if (wantsEnv && spec.ReflectionTobj != null) {
            try {
                cube = CubemapLibrary.Get(spec.ReflectionTobj);
            } catch (Exception e) {
                CoreLog.Warn($"[material] eut2 cubemap failed ({spec.EffectName}): {e.Message}");
            }
        }
        bool useEnv = cube != null && spec.EnvFactor is { Length: >= 1 };
        bool noFresnel = spec.EffectName.Contains("nofresnel", StringComparison.Ordinal);

        result.SetShaderParameter("albedo_texture", albedo);
        result.SetShaderParameter("albedo_tint", albedoTint);
        result.SetShaderParameter("use_vertex_color", GraphicsSettings.UseVertexColor);
        result.SetShaderParameter("vertex_color_gain", spec.VertexColorGain);
        result.SetShaderParameter("use_alpha_cutout", spec.AlphaTest);
        result.SetShaderParameter("alpha_scissor", Math.Clamp(spec.AlphaRef, 0.01f, 1f));
        result.SetShaderParameter("use_planar_uv", spec.PlanarUv);
        result.SetShaderParameter("uv_scale", new Vector2(1f, 1f));
        result.SetShaderParameter("roughness", spec.Roughness);
        result.SetShaderParameter("specular_amount", spec.SpecularAmount);
        result.SetShaderParameter("metallic", 0f);
        result.SetShaderParameter("use_paint", paint);
        result.SetShaderParameter("paint_color", paintColor);
        result.SetShaderParameter("use_env", useEnv);
        result.SetShaderParameter("use_nofresnel", noFresnel);
        if (useEnv) {
            result.SetShaderParameter("env_cube", cube);
            result.SetShaderParameter("env_factor", MaterialGlobals.EnvironmentTint(spec.EnvFactor));
        }
        // add_ambient=1 的材质在背光面补一点天空环境光；强度用太阳 ambient 的 12%，
        // 只影响观感、不参与物理量（原版是 LIT 的环境项，这里近似为 EMISSION 抬升）。
        bool addAmbient = mat.add_ambient > 0.5f;
        result.SetShaderParameter("use_add_ambient", addAmbient);
        if (addAmbient) {
            int[] ambient = MaterialGlobals.Sun.Ambient;
            result.SetShaderParameter("ambient_color", new Vector3(
                ambient.Length > 0 ? Math.Clamp(ambient[0] / 255f, 0f, 1f) : 0.5f,
                ambient.Length > 1 ? Math.Clamp(ambient[1] / 255f, 0f, 1f) : 0.5f,
                ambient.Length > 2 ? Math.Clamp(ambient[2] / 255f, 0f, 1f) : 0.5f));
        }

        material = result;
        SurfaceCount++;
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_MATERIAL_DEBUG") == "1") {
            string tex0 = spec.TexturePaths.Length > 0 ? spec.TexturePaths[0] : "<none>";
            CoreLog.Info($"[eut2] surface effect={spec.EffectName} tex0={tex0} spec={spec.SpecularAmount:F2} rough={spec.Roughness:F2} env={useEnv} paint={paint} addAmb={addAmbient}");
        }
        return true;
    }

    static Shader? LoadSurfaceShader() {
        if (_shader != null) {
            return _shader;
        }
        _shader = GD.Load<Shader>(ShaderPath);
        if (_shader == null) {
            CoreLog.Warn($"[material] eut2 shader not found ({ShaderPath}), falling back to bus families");
        }
        return _shader;
    }
}
