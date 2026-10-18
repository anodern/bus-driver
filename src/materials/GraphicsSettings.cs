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

    /// <summary>Use object-space planar UV generation for <c>tg0/tg1</c> effects. Off by default because
    /// the procedural road/terrain meshes already supply calibrated UVs (see P0 plan, tg/aux calibration).</summary>
    public static bool UsePlanarUv { get; set; }

    /// <summary>Normal-map scroll speed for water; small value adds life to the original still water.</summary>
    public static float WaterFlowSpeed { get; set; } = 0.015f;

    /// <summary>Water normal-map strength multiplier applied on top of the material's aux[0].</summary>
    public static float WaterNormalStrength { get; set; } = 1.0f;
}
