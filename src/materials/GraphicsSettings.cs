namespace BusDriver;

public enum GraphicsProfile {
    Modern,
    Classic,
}

/// <summary>Runtime graphics switches shared by the material/environment layers.</summary>
public static class GraphicsSettings {
    public static GraphicsProfile Profile { get; set; } = GraphicsProfile.Modern;

    /// <summary>Use the shipped 6-face reflection cubemaps as an additive legacy term (keeps the original
    /// "constant environment colour × cubemap" look). When off, Godot reflection probes/sky/SSR are used.</summary>
    public static bool StyleLegacyEnv { get; set; }

    /// <summary>Keep the original square-exponential fog feel as an additional shader-side fog term (P1).</summary>
    public static bool StyleExp2Fog { get; set; }

    /// <summary>Vertex colours are normalized with gain 2 for lit families; disabled only for debugging.</summary>
    public static bool UseVertexColor { get; set; } = true;

    /// <summary>
    /// Original <c>dif_spec</c>/<c>dif_spec.add.env</c> multiply their specular and env-reflection terms by
    /// the base texture's alpha (<c>tex.a·S</c>, <c>f·tex.a·env·cube</c>). The shipped building textures use
    /// that alpha channel as the glass/metal mask (measured e.g. newyork2_base1: 32% alpha=0, 68% partial),
    /// so without this the whole façade gets uniform specular/reflection. Enabled by default to match the
    /// original; <c>BUSDRIVER_ALPHA_SPEC_MASK=0</c> turns it off for A/B.
    /// </summary>
    public static bool AlphaSpecularMask { get; set; } = true;

    /// <summary>Use object-space planar UV generation for <c>tg0/tg1</c> effects. Off by default because
    /// the procedural road/terrain meshes already supply calibrated UVs (see P0 plan, tg/aux calibration).</summary>
    public static bool UsePlanarUv { get; set; }

    /// <summary>Normal-map scroll speed for water; small value adds life to the original still water.</summary>
    public static float WaterFlowSpeed { get; set; } = 0.015f;

    /// <summary>Water normal-map strength multiplier applied on top of the material's aux[0].</summary>
    public static float WaterNormalStrength { get; set; } = 1.0f;

    static GraphicsSettings() {
        // A/B switch for the tex.a specular/env mask (see AlphaSpecularMask).
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_ALPHA_SPEC_MASK") == "0") {
            AlphaSpecularMask = false;
        }
        // 原版"常量环境色 × vehicle_reflection 立方图"加法项：开启后 add.env 族不再依赖
        // Godot Sky/SSR（暗部车漆会反射周围暗环境，出现软黑斑），改用材质自带立方图。
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_LEGACY_ENV") == "1") {
            StyleLegacyEnv = true;
        }
    }
}
