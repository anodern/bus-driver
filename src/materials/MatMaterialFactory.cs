using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>
/// Material factory entry point used by all world/vehicle loaders.
///
/// <para><see cref="GraphicsProfile.Modern"/> now routes through <see cref="MaterialConverter"/>,
/// which selects a per-effect-family gdshader (PBR + original-specific terms).
/// <see cref="GraphicsProfile.Classic"/> keeps the original heuristic <see cref="StandardMaterial3D"/>
/// fallback until the legacy-faithful renderer (Tier B) is implemented.</para>
/// </summary>
public static class MatMaterialFactory {
    public static Material Create(MatFile mat) {
        if (GraphicsSettings.Profile == GraphicsProfile.Modern) {
            // SCS "eut2" 材质（Scania TDS 2012 / ETS2 早期数据包）走独立移植链；bus.* 仍走原转换器。
            if (ScaniaMaterialFactory.TryCreate(mat, out Material? scania) && scania != null) {
                return scania;
            }
            // 实验：把 bus.* 也交给 Scania 受光表面着色器（BUSDRIVER_SCANIA_EUT2_FOR_ALL=1）。
            if (ScaniaMaterialFactory.ForceForAllEnabled
                && ScaniaMaterialFactory.TryCreateForAnyEffect(mat, out Material? forced) && forced != null) {
                return forced;
            }
            Material busMaterial = MaterialConverter.Create(mat);
            if (System.Environment.GetEnvironmentVariable("BUSDRIVER_MATERIAL_DEBUG") == "1") {
                MaterialSpec spec = MaterialSpec.FromMat(mat);
                string tex0 = spec.TexturePaths.Length > 0 ? spec.TexturePaths[0] : "<none>";
                CoreLog.Info($"[bus] effect={spec.EffectName} family={spec.Family} tex0={tex0} paint={spec.Paint} spec={spec.SpecularAmount:F2}");
            }
            return busMaterial;
        }
        return CreateClassic(mat);
    }

    /// <summary>Kept for compatibility; returns the shader material of the Modern profile if applicable.</summary>
    public static ShaderMaterial? CreateModern(MatFile mat) {
        return MaterialConverter.Create(mat) as ShaderMaterial;
    }

    public static StandardMaterial3D CreateClassic(MatFile mat) {
        var shaderClass = MatShaderClassifier.Classify(mat.shader);
        var material = new StandardMaterial3D {
            ResourceName = mat.matPath,
            AlbedoColor = Colors.White,
        };

        // Set roughness based on shader features.
        bool hasSpecular = mat.shader.Contains("dif_spec");
        material.Roughness = hasSpecular ? 0.5f : 0.9f;

        // Unlit materials: disable shading.
        if (shaderClass == MatShaderClass.Unlit) {
            material.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
        }

        // Emissive / luminance.
        if (shaderClass == MatShaderClass.Emissive) {
            material.EmissionEnabled = true;
            material.EmissionEnergyMultiplier = 2f;
            if (mat.shader.Contains(".a.")) {
                material.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
                material.AlphaScissorThreshold = GetDifLumAlphaScissorThreshold();
            }
        } else if (shaderClass == MatShaderClass.AlphaCutout) {
            material.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            material.AlphaScissorThreshold = GetAlphaScissorThreshold(mat.shader);
        }

        ApplyAlbedo(material, mat);
        if (shaderClass == MatShaderClass.Emissive && material.AlbedoTexture != null) {
            material.EmissionTexture = material.AlbedoTexture;
        }
        ApplyDiffuseTint(material, mat);
        return material;
    }

    static void ApplyAlbedo(StandardMaterial3D material, MatFile mat) {
        if (mat.tobjs.Length > 0 && mat.tobjs[0].ImageData != null) {
            var tex = DdsTextureFactory.CreateTexture(mat.tobjs[0].ImageData, mat.tobjs[0].tobjPath);
            if (tex != null) {
                material.AlbedoTexture = tex;
            }
        }
    }

    static void ApplyDiffuseTint(StandardMaterial3D material, MatFile mat) {
        if (mat.diffuse is { Length: >= 3 }) {
            // .mat diffuse is a linear multiplier; StandardMaterial3D color parameters are uploaded
            // as sRGB (Godot converts them to linear), so pre-encode to keep the intended linear value.
            material.AlbedoColor = new Color(mat.diffuse[0], mat.diffuse[1], mat.diffuse[2]).LinearToSrgb();
        }
    }

    static float GetAlphaScissorThreshold(string shaderName) {
        return shaderName.Contains("decal") ? 0.1f : 0.5f;
    }

    // dif_lum.a uses alpha as luminance; only discard fully transparent texels.
    static float GetDifLumAlphaScissorThreshold() => 0.01f;
}
