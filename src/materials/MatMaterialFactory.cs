using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

public static class MatMaterialFactory {
    static Shader? _worldPbrShader;
    static Shader? _worldUnlitShader;
    static Shader? _worldWaterShader;
    static Shader? _worldDifLumShader;

    public static Material Create(MatFile mat) {
        if (IsDecalOverlay(mat.shader) || IsDifLum(mat.shader)) {
            return CreateModern(mat);
        }

        return GraphicsSettings.Profile == GraphicsProfile.Modern
            ? CreateModern(mat)
            : CreateClassic(mat);
    }

    public static StandardMaterial3D CreateClassic(MatFile mat) {
        var shaderClass = MatShaderClassifier.Classify(mat.shader);
        var material = new StandardMaterial3D {
            ResourceName = mat.matPath,
            AlbedoColor = Colors.White,
        };

        // Set roughness based on shader features
        bool hasSpecular = mat.shader.Contains("dif_spec");
        material.Roughness = hasSpecular ? 0.5f : 0.9f;

        // Unlit materials: disable shading
        if (shaderClass == MatShaderClass.Unlit) {
            material.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
        }

        // Emissive / luminance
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

    public static ShaderMaterial CreateModern(MatFile mat) {
        var shaderClass = MatShaderClassifier.Classify(mat.shader);
        Shader shader;
        ShaderMaterial material;

        if (shaderClass == MatShaderClass.Water) {
            _worldWaterShader ??= GD.Load<Shader>("res://shaders/world_water.gdshader");
            shader = _worldWaterShader;
        } else if (shaderClass == MatShaderClass.Emissive) {
            _worldDifLumShader ??= GD.Load<Shader>("res://shaders/world_dif_lum.gdshader");
            shader = _worldDifLumShader;
        } else if (shaderClass == MatShaderClass.Unlit) {
            _worldUnlitShader ??= GD.Load<Shader>("res://shaders/world_unlit.gdshader");
            shader = _worldUnlitShader;
        } else {
            _worldPbrShader ??= GD.Load<Shader>("res://shaders/world_pbr.gdshader");
            shader = _worldPbrShader;
        }

        material = new ShaderMaterial {
            ResourceName = mat.matPath,
            Shader = shader,
        };

        // Apply texture
        if (mat.tobjs.Length > 0 && mat.tobjs[0].ImageData != null) {
            var tex = DdsTextureFactory.CreateTexture(mat.tobjs[0].ImageData, mat.tobjs[0].tobjPath);
            if (tex != null) {
                var textureParam = shaderClass == MatShaderClass.Water ? "water_texture" : "albedo_texture";
                material.SetShaderParameter(textureParam, tex);
            }
        }

        // Diffuse tint
        if (mat.diffuse is { Length: >= 3 }) {
            material.SetShaderParameter("albedo_color", new Color(mat.diffuse[0], mat.diffuse[1], mat.diffuse[2]));
        } else {
            material.SetShaderParameter("albedo_color", Colors.White);
        }

        if (shaderClass == MatShaderClass.Emissive) {
            material.SetShaderParameter("emissive_boost", 2f);
            if (mat.shader.Contains(".a.")) {
                material.SetShaderParameter("use_alpha_cutout", true);
                material.SetShaderParameter("alpha_scissor", GetDifLumAlphaScissorThreshold());
            }
        } else if (shaderClass == MatShaderClass.AlphaCutout) {
            material.SetShaderParameter("use_alpha_cutout", true);
            material.SetShaderParameter("alpha_scissor", GetAlphaScissorThreshold(mat.shader));
        }

        if (IsDecalOverlay(mat.shader)) {
            material.SetShaderParameter("use_depth_bias", true);
            material.SetShaderParameter("depth_bias", 0.002f);
        }

        // PBR-specific parameters (only set on PBR shader)
        if (shaderClass is not (MatShaderClass.Unlit or MatShaderClass.Water or MatShaderClass.Emissive)) {
            bool hasSpecular = mat.shader.Contains("dif_spec") || mat.shader.Contains("add.env");
            material.SetShaderParameter("roughness", hasSpecular ? 0.45f : 0.85f);
            material.SetShaderParameter("metallic", 0f);

            if (UsesAlphaSmoothness(mat, shaderClass)) {
                material.SetShaderParameter("use_alpha_smoothness", true);
            }

            // Normal map
            if (mat.tobjs.Length > 1 && ShouldUseAsNormalMap(mat, 1) && mat.tobjs[1].ImageData != null) {
                var normal = DdsTextureFactory.CreateTexture(mat.tobjs[1].ImageData, mat.tobjs[1].tobjPath);
                if (normal != null) {
                    material.SetShaderParameter("normal_texture", normal);
                }
            }
        }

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
            material.AlbedoColor = new Color(mat.diffuse[0], mat.diffuse[1], mat.diffuse[2]);
        }
    }

    static bool IsDecalOverlay(string shaderName) {
        return shaderName.Contains("decal");
    }

    static bool IsDifLum(string shaderName) {
        return shaderName.Contains("dif_lum");
    }

    static float GetAlphaScissorThreshold(string shaderName) {
        return IsDecalOverlay(shaderName) ? 0.1f : 0.5f;
    }

    // dif_lum.a uses alpha as luminance; only discard fully transparent texels.
    static float GetDifLumAlphaScissorThreshold() => 0.01f;

    static bool UsesAlphaSmoothness(MatFile mat, MatShaderClass shaderClass) {
        // Alpha smoothness is only for PBR materials with specular or env
        if (shaderClass is MatShaderClass.AlphaCutout or MatShaderClass.Unlit or MatShaderClass.Emissive) {
            return false;
        }

        var imageData = mat.tobjs.Length > 0 ? mat.tobjs[0].ImageData : null;
        if (imageData == null) {
            return false;
        }

        bool hasSpecularOrEnv = mat.shader.Contains("dif_spec") || mat.shader.Contains("add.env");
        return hasSpecularOrEnv && imageData.Format is DdsPixelFormat.Dxt3 or DdsPixelFormat.Dxt5 or DdsPixelFormat.Rgba8;
    }

    static bool ShouldUseAsNormalMap(MatFile mat, int textureIndex) {
        if (textureIndex < 0 || textureIndex >= mat.tobjs.Length) {
            return false;
        }

        string path = (mat.texturePaths.Length > textureIndex ? mat.texturePaths[textureIndex] : mat.tobjs[textureIndex].tobjPath).ToLowerInvariant();
        return mat.shader.Contains("nmap")
            || mat.shader.Contains("normal")
            || path.Contains("normal")
            || path.Contains("nmap")
            || path.EndsWith("_n.tobj")
            || path.EndsWith("_n.dds");
    }
}
