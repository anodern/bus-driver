using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Godot;

public static class DdsTextureFactory {
    public static ImageTexture? CreateTexture(DdsImageData? data) {
        if (data == null || data.Data.Length == 0) {
            return null;
        }

        Image? image = data.Format switch {
            DdsPixelFormat.Dxt1 => Image.CreateFromData(data.Width, data.Height, false, Image.Format.Dxt1, data.Data),
            DdsPixelFormat.Dxt5 => Image.CreateFromData(data.Width, data.Height, false, Image.Format.Dxt5, data.Data),
            DdsPixelFormat.Rgba8 => Image.CreateFromData(data.Width, data.Height, false, Image.Format.Rgba8, data.Data),
            _ => null,
        };

        if (image == null) {
            return null;
        }

        if (data.FlipY) {
            image.FlipY();
        }

        return ImageTexture.CreateFromImage(image);
    }
}
