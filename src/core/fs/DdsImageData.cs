namespace BusDriver.Core.fs;

public enum DdsPixelFormat {
    Rgba8,
    Dxt1,
    Dxt3,
    Dxt5,
    Bc7,
    // Added for ETS2 1.50+ HashFS v2 textures (see TobjTexture). Godot's DdsTextureFactory
    // currently maps only the formats above; new consumers must handle these explicitly.
    Bc5,
    Bc4,
    R8,
}

public sealed class DdsImageData {
    public int Width { get; init; }
    public int Height { get; init; }
    public DdsPixelFormat Format { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public bool FlipY { get; init; } = true;
    public int MipMapCount { get; init; } = 1;
}
