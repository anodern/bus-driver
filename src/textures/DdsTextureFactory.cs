using BusDriver.Core.fs;
using Godot;
using System.Collections.Generic;

namespace BusDriver;

public static class DdsTextureFactory {
    static readonly Dictionary<string, ImageTexture> _cache = new();

    public static ImageTexture? CreateTexture(DdsImageData? data, string? resourceName = null) {
        if (data == null || data.Data.Length == 0) {
            return null;
        }

        if (resourceName != null && _cache.TryGetValue(resourceName, out var cachedTexture)) {
            return cachedTexture;
        }

        bool useMipmaps = data.MipMapCount > 1;
        Image? image = data.Format switch {
            DdsPixelFormat.Dxt1 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Dxt1, data.Data),
            DdsPixelFormat.Dxt3 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Dxt3, data.Data),
            DdsPixelFormat.Dxt5 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Dxt5, data.Data),
            DdsPixelFormat.Bc7 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.BptcRgba, data.Data),
            DdsPixelFormat.Rgba8 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Rgba8, data.Data),
            _ => null,
        };

        if (image == null) {
            return null;
        }

        var texture = ImageTexture.CreateFromImage(image);
        if (resourceName != null) {
            texture.ResourceName = resourceName;
            _cache[resourceName] = texture;
        }
        return texture;
    }
}
