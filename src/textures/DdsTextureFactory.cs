using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

public static class DdsTextureFactory {
    public static ImageTexture? CreateTexture(DdsImageData? data, string? resourceName = null) {
        if (data == null || data.Data.Length == 0) {
            return null;
        }

        bool useMipmaps = data.MipMapCount > 1;
        Image? image = data.Format switch {
            DdsPixelFormat.Dxt1 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Dxt1, data.Data),
            DdsPixelFormat.Dxt3 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Dxt3, data.Data),
            DdsPixelFormat.Dxt5 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Dxt5, data.Data),
            DdsPixelFormat.Rgba8 => Image.CreateFromData(data.Width, data.Height, false, Image.Format.Rgba8, data.Data),
            _ => null,
        };

        if (image == null) {
            return null;
        }

        var texture = ImageTexture.CreateFromImage(image);
        if (resourceName != null) {
            texture.ResourceName = resourceName;
        }
        return texture;
    }
}
