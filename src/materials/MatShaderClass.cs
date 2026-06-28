namespace BusDriver;

/// <summary>Rendering classification derived from the shader name in a .mat file.</summary>
public enum MatShaderClass {
    /// <summary>Standard diffuse or diffuse+specular PBR material.</summary>
    Standard,

    /// <summary>Alpha-scissor cutout material (shader contains <c>.a.</c> or <c>none_spec</c>).</summary>
    AlphaCutout,

    /// <summary>Unlit / unshaded material (flat, sign, flare, sky).</summary>
    Unlit,

    /// <summary>Material with additive environment reflection (<c>add.env</c>).</summary>
    Env,

    /// <summary>Self-illuminated / emissive material (<c>dif_lum</c>).</summary>
    Emissive,

    /// <summary>Opaque water material (<c>bus.water.fx</c>).</summary>
    Water,
}

public static class MatShaderClassifier {
    /// <summary>Inspect the shader name from a <c>.mat</c> file and return its rendering class.</summary>
    public static MatShaderClass Classify(string shaderName) {
        if (string.IsNullOrWhiteSpace(shaderName)) {
            return MatShaderClass.Standard;
        }

        // Unlit materials — render without directional lighting
        if (shaderName.Contains("flat.") || shaderName.Contains("sign") ||
            shaderName.Contains("flare") || shaderName.Contains("sky")) {
            return MatShaderClass.Unlit;
        }

        // Alpha cutout — binary transparency via texture alpha channel
        // ".a." variants: dif.a.fx, dif_spec.a.fx, dif_lum.a.fx, flat.dif.a.fx, etc.
        if (shaderName.Contains(".a.") || shaderName.Contains("none_spec")) {
            return MatShaderClass.AlphaCutout;
        }

        // Emissive — self-illuminated (diffuse + luminance)
        if (shaderName.Contains("dif_lum")) {
            return MatShaderClass.Emissive;
        }

        if (shaderName.Contains("water")) {
            return MatShaderClass.Water;
        }

        // Environment-mapped — additive cube map reflection
        if (shaderName.Contains("add.env")) {
            return MatShaderClass.Env;
        }

        return MatShaderClass.Standard;
    }
}
