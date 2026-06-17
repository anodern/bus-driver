using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Godot;

public static class MatMaterialFactory {
    public static StandardMaterial3D Create(MatFile mat) {
        var material = new StandardMaterial3D {
            ResourceName = mat.matPath,
            AlbedoColor = Colors.White,
            Roughness = mat.shader.Contains("dif_spec") ? 0.5f : 0.9f,
        };

        if (mat.tobjs.Length > 0 && mat.tobjs[0].ImageData != null) {
            var tex = DdsTextureFactory.CreateTexture(mat.tobjs[0].ImageData);
            if (tex != null) {
                material.AlbedoTexture = tex;
            }
        }

        if (mat.shader.Contains("none_spec")) {
            material.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        }

        if (mat.diffuse is { Length: >= 3 }) {
            material.AlbedoColor = new Color(mat.diffuse[0], mat.diffuse[1], mat.diffuse[2]);
        }

        return material;
    }
}
