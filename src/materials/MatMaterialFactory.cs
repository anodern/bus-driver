using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

public static class MatMaterialFactory {
    static Shader? _worldPbrShader;

    public static Material Create(MatFile mat) {
        return GraphicsSettings.Profile == GraphicsProfile.Modern
            ? CreateModern(mat)
            : CreateClassic(mat);
    }

    public static StandardMaterial3D CreateClassic(MatFile mat) {
        var material = new StandardMaterial3D {
            ResourceName = mat.matPath,
            AlbedoColor = Colors.White,
            Roughness = mat.shader.Contains("dif_spec") ? 0.5f : 0.9f,
        };

        ApplyAlbedo(material, mat);
        ApplyAlpha(material, mat);
        ApplyDiffuseTint(material, mat);
        return material;
    }

    public static ShaderMaterial CreateModern(MatFile mat) {
        _worldPbrShader ??= GD.Load<Shader>("res://shaders/world_pbr.gdshader");
        var material = new ShaderMaterial {
            ResourceName = mat.matPath,
            Shader = _worldPbrShader,
        };

        material.SetShaderParameter("albedo_color", Colors.White);
        material.SetShaderParameter("roughness", mat.shader.Contains("dif_spec") ? 0.45f : 0.85f);
        material.SetShaderParameter("metallic", 0f);
        material.SetShaderParameter("use_alpha_cutout", mat.shader.Contains("none_spec"));
        material.SetShaderParameter("alpha_scissor", 0.5f);

        if (mat.tobjs.Length > 0 && mat.tobjs[0].ImageData != null) {
            var tex = DdsTextureFactory.CreateTexture(mat.tobjs[0].ImageData, mat.tobjs[0].tobjPath);
            if (tex != null) {
                material.SetShaderParameter("albedo_texture", tex);
            }
        }

        if (mat.tobjs.Length > 1 && mat.tobjs[1].ImageData != null) {
            var normal = DdsTextureFactory.CreateTexture(mat.tobjs[1].ImageData, mat.tobjs[1].tobjPath);
            if (normal != null) {
                material.SetShaderParameter("normal_texture", normal);
            }
        }

        if (mat.diffuse is { Length: >= 3 }) {
            material.SetShaderParameter("albedo_color", new Color(mat.diffuse[0], mat.diffuse[1], mat.diffuse[2]));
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

    static void ApplyAlpha(StandardMaterial3D material, MatFile mat) {
        if (mat.shader.Contains("none_spec")) {
            material.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            material.AlphaScissorThreshold = 0.5f;
        }
    }

    static void ApplyDiffuseTint(StandardMaterial3D material, MatFile mat) {
        if (mat.diffuse is { Length: >= 3 }) {
            material.AlbedoColor = new Color(mat.diffuse[0], mat.diffuse[1], mat.diffuse[2]);
        }
    }
}
