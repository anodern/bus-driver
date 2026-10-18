using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>
/// Builds Godot <see cref="Cubemap"/> resources from the shipped 6-face <c>.tobj</c> environment maps.
/// Delegates to the robust DDS conversion in <see cref="DdsTextureFactory.CreateCubemap(TobjFile)"/>
/// (handles short/absent mip chains, decompression and consistent face formats).
/// </summary>
public static class CubemapLibrary {
    /// <summary>
    /// Creates (and caches) a 6-layer cubemap from a cube <c>.tobj</c>. Face order follows the stored
    /// path order; axis/handedness mapping is deliberately not guessed (see docs/material-p0-plan.md).
    /// Returns null for 2D textures, incomplete faces or unsupported DDS formats.
    /// </summary>
    public static Cubemap? Get(TobjFile? tobj) {
        return tobj == null ? null : DdsTextureFactory.CreateCubemap(tobj);
    }
}
