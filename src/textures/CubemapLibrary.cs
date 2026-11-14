using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>
/// Builds Godot <see cref="Cubemap"/> resources from the shipped environment <c>.tobj</c> maps.
/// Bus Driver's <c>vehicle_reflection</c> is a 3-part cylindrical sky (side panorama + top/bottom caps)
/// and is resampled by <see cref="DdsTextureFactory.CreateCylindricalEnvCubemap(TobjFile)"/>; true
/// 6-face cube tobjs (Scania/ETS2) keep the raw face-order conversion.
/// </summary>
public static class CubemapLibrary {
    /// <summary>
    /// Creates (and caches) a cubemap from an environment <c>.tobj</c>. Face order follows the stored
    /// path order for true cubes; the 3-part cylinder is resampled into proper faces. Returns null for
    /// 2D textures, incomplete faces or unsupported DDS formats.
    /// </summary>
    public static Cubemap? Get(TobjFile? tobj) {
        // Dev A/B: drop the legacy cube entirely and let the PBR path use Godot Sky/SSR instead.
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_NO_CUBE_ENV") == "1") {
            return null;
        }
        if (tobj == null) {
            return null;
        }
        if (DdsTextureFactory.IsCylindricalEnv(tobj)) {
            // 原版 Bus Driver / Scania 的环境是“柱面全景 + 顶/底盖”；按方向重采样成真正的 6 面立方图，
            // 不再把整张全景图当成 6 个 cube face（那会得到严重拉伸的暗部反射）。
            // 车漆/玻璃默认仍走 Godot SSR（见 MaterialConverter.ShouldUseLegacyEnv），
            // BUSDRIVER_LEGACY_ENV=1 时才让 bus 材质采样这张重建后的立方图。
            return DdsTextureFactory.CreateCylindricalEnvCubemap(tobj);
        }
        return DdsTextureFactory.CreateCubemap(tobj);
    }
}
