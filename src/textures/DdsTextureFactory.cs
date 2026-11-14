using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;
using System;
using System.Collections.Generic;

namespace BusDriver;

public static class DdsTextureFactory {
    static readonly Dictionary<string, ImageTexture> _cache = new();

    /// <summary>
    /// 立方体贴图缓存，与 2D 的 <see cref="_cache"/> 分开：两者资源类型不同（<see cref="ImageTexture"/>
    /// 与 <see cref="Cubemap"/>），同一个 tobj 路径只可能是其中一种。
    /// </summary>
    static readonly Dictionary<string, Cubemap> _cubemapCache = new();

    /// <summary>已经告警过的资源键：同一张坏纹理可能在几千个材质里被反复请求，只报告一次。</summary>
    static readonly HashSet<string> _warned = new();

    public static ImageTexture? CreateTexture(DdsImageData? data, string? resourceName = null) {
        if (data == null || data.Data.Length == 0) {
            return null;
        }

        if (resourceName != null && _cache.TryGetValue(resourceName, out var cachedTexture)) {
            return cachedTexture;
        }

        Image? image = CreateImage(data, resourceName);
        if (image == null) {
            return null;
        }

        ImageTexture? texture = ImageTexture.CreateFromImage(image);
        if (texture == null) {
            // 空 Image / 非法尺寸时 Godot 会返回空引用；这里退回 null 让调用方用 fallback 材质，
            // 而不是在 texture.ResourceName 上抛 NRE。
            WarnOnce(resourceName, $"DdsTextureFactory: ImageTexture.CreateFromImage failed ({Describe(data)})");
            return null;
        }

        if (resourceName != null) {
            texture.ResourceName = resourceName;
            _cache[resourceName] = texture;
        }
        return texture;
    }

    /// <summary>
    /// 六面立方体 <c>.tobj</c> → Godot <see cref="Cubemap"/>（legacy 环境反射用；见 docs/material-p0-plan.md）。
    ///
    /// <para>只在 <c>IsCube</c> 且解码出正好 6 个面时创建；<b>面顺序按 <see cref="TobjFile.Paths"/> 的存储
    /// 顺序原样交给 Godot</b>，不猜测轴/手性 —— 朝向标定是后续独立步骤，这里保持数据可逆。</para>
    ///
    /// <para>六个面统一解压成 RGBA8 并重建完整 mip 链：<see cref="ImageTextureLayered.CreateFromImages"/>
    /// 要求各面同尺寸、同格式、同 mipmap 设置，而压缩 DDS 的 mip 链经常比 Godot 期望的完整链短
    /// （见 <see cref="CreateImage"/>），统一重建最稳妥。</para>
    ///
    /// <para>结果按 tobj 路径缓存：反射立方在多个材质间共享，重复解码代价高。失败时返回 null 且不写缓存，
    /// 调用方可退回 Sky/ReflectionProbe。</para>
    /// </summary>
    public static Cubemap? CreateCubemap(TobjFile tobj) {
        if (tobj == null || !tobj.IsCube || tobj.FaceImages.Length != 6) {
            return null;
        }
        // 3 段式柱面环境不是立方图：必须走 CreateCylindricalEnvCubemap，不能按 6 面原样塞给 Godot。
        if (IsCylindricalEnv(tobj)) {
            return null;
        }

        string resourceName = tobj.tobjPath;
        if (_cubemapCache.TryGetValue(resourceName, out Cubemap? cached)) {
            return cached;
        }

        var images = new Godot.Collections.Array<Image>();
        int width = 0;
        int height = 0;
        for (int face = 0; face < tobj.FaceImages.Length; face++) {
            DdsImageData? data = tobj.FaceImages[face];
            if (data == null || data.Data.Length == 0) {
                WarnOnce($"{resourceName}#face{face}",
                    $"DdsTextureFactory: cubemap '{resourceName}' face {face} has no DDS data");
                return null;
            }

            // Cube 要求六面同尺寸；尺寸取第一面，不做重采样。
            if (face == 0) {
                width = data.Width;
                height = data.Height;
            } else if (data.Width != width || data.Height != height) {
                WarnOnce($"{resourceName}#face{face}",
                    $"DdsTextureFactory: cubemap '{resourceName}' face {face} is {data.Width}x{data.Height}, " +
                    $"expected {width}x{height} (from face 0)");
                return null;
            }

            Image? image = CreateImage(data, $"{resourceName}#face{face}");
            if (image == null) {
                return null;
            }

            if (image.IsCompressed()) {
                Error decompress = image.Decompress();
                if (decompress != Error.Ok) {
                    WarnOnce($"{resourceName}#face{face}",
                        $"DdsTextureFactory: cubemap '{resourceName}' face {face} decompress failed ({decompress})");
                    return null;
                }
            }
            image.GenerateMipmaps();
            images.Add(image);
        }

        // 兜底校验：各面的格式和 mipmap 设置必须一致，否则 CreateFromImages 整体失败。
        Image.Format format = images[0].GetFormat();
        bool mipmapped = images[0].HasMipmaps();
        for (int i = 1; i < images.Count; i++) {
            if (images[i].GetFormat() != format || images[i].HasMipmaps() != mipmapped) {
                WarnOnce(resourceName,
                    $"DdsTextureFactory: cubemap '{resourceName}' face {i} is {images[i].GetFormat()}" +
                    $"/mips={images[i].HasMipmaps()}, inconsistent with face 0 ({format}/mips={mipmapped})");
                return null;
            }
        }

        var cubemap = new Cubemap();
        Error createError = cubemap.CreateFromImages(images);
        if (createError != Error.Ok) {
            WarnOnce(resourceName, $"DdsTextureFactory: cubemap '{resourceName}' creation failed ({createError})");
            cubemap.Dispose();
            return null;
        }

        cubemap.ResourceName = resourceName;
        _cubemapCache[resourceName] = cubemap;
        return cubemap;
    }

    /// <summary>
    /// True for the shipped Bus Driver environment tobjs: 6 face slots but only 3 distinct images in the
    /// <c>s,s,t,b,s,s</c> order (a cylindrical panorama plus top/bottom caps, not a cube).
    /// </summary>
    public static bool IsCylindricalEnv(TobjFile? tobj) {
        if (tobj == null || !tobj.IsCube || tobj.Paths.Length != 6) {
            return false;
        }
        string[] p = tobj.Paths;
        return p[0] == p[1] && p[1] == p[4] && p[4] == p[5] && p[2] != p[0] && p[3] != p[0];
    }

    /// <summary>
    /// Bus Driver 的“环境贴图”不是六面立方图：<c>vehicle_reflection.tobj</c> 的 6 个 face 槽是
    /// <c>s, s, t, b, s, s</c>，其中 <c>generic_s.dds</c> 是一张 **360° 柱面全景**（天空+地平线+地面），
    /// <c>generic_t/b.dds</c> 是顶/底盖。把整张柱面图当成 6 个 cube face 会得到严重的拉伸反射
    /// （暗部车窗上的“奇怪黑影”）。
    ///
    /// <para>这里按方向把 3 段式环境重采样成真正的 6 面 cubemap：侧面 4 面按
    /// <c>u = atan2(x,z)/2π + 0.5</c>、<c>v = 0.5 − asin(y)/π</c> 采样柱面；+Y/−Y 用顶/底盖的
    /// 鱼眼径向映射。无法识别该模式或缺图时返回 null，调用方回退 Sky/SSR。</para>
    /// </summary>
    public static Cubemap? CreateCylindricalEnvCubemap(TobjFile? tobj) {
        if (!IsCylindricalEnv(tobj) || tobj!.FaceImages.Length != 6) {
            return null;
        }

        string resourceName = tobj.tobjPath;
        if (_cubemapCache.TryGetValue(resourceName, out Cubemap? cached)) {
            return cached;
        }

        Image? sideImg = CreateSampleImage(tobj.FaceImages[0], resourceName + "#side");
        Image? topImg = CreateSampleImage(tobj.FaceImages[2], resourceName + "#top");
        Image? bottomImg = CreateSampleImage(tobj.FaceImages[3], resourceName + "#bottom");
        if (sideImg == null || topImg == null || bottomImg == null) {
            return null;
        }

        byte[] side = sideImg.GetData();
        byte[] top = topImg.GetData();
        byte[] bottom = bottomImg.GetData();
        int sideW = sideImg.GetWidth();
        int sideH = sideImg.GetHeight();
        int topW = topImg.GetWidth();
        int topH = topImg.GetHeight();
        int bottomW = bottomImg.GetWidth();
        int bottomH = bottomImg.GetHeight();

        // Cubemap 六面必须同尺寸且同格式；环境图很小，取 256 足够（且避免一次 512²×6 的采样开销）。
        int size = Math.Clamp(sideW, 64, 256);
        var images = new Godot.Collections.Array<Image>();
        for (int face = 0; face < 6; face++) {
            byte[] texels = new byte[size * size * 4];
            for (int y = 0; y < size; y++) {
                float t = 1f - 2f * (y + 0.5f) / size; // 图像顶部 = +v
                for (int x = 0; x < size; x++) {
                    float s = 2f * (x + 0.5f) / size - 1f;
                    Direction(face, s, t, out float dx, out float dy, out float dz);
                    float len = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                    dx /= len;
                    dy /= len;
                    dz /= len;

                    byte[] src;
                    int sw;
                    int sh;
                    float u;
                    float v;
                    if (face == 2) {
                        // +Y：顶盖鱼眼（中心=天顶，边缘=地平线）。
                        float theta = MathF.Acos(Math.Clamp(dy, -1f, 1f));
                        float r = Math.Clamp(theta / (MathF.PI * 0.5f), 0f, 1f);
                        float az = MathF.Atan2(dx, dz);
                        u = 0.5f + 0.5f * r * MathF.Cos(az);
                        v = 0.5f + 0.5f * r * MathF.Sin(az);
                        src = top;
                        sw = topW;
                        sh = topH;
                    } else if (face == 3) {
                        // -Y：底盖，同样径向映射。
                        float theta = MathF.Acos(Math.Clamp(-dy, -1f, 1f));
                        float r = Math.Clamp(theta / (MathF.PI * 0.5f), 0f, 1f);
                        float az = MathF.Atan2(dx, dz);
                        u = 0.5f + 0.5f * r * MathF.Cos(az);
                        v = 0.5f + 0.5f * r * MathF.Sin(az);
                        src = bottom;
                        sw = bottomW;
                        sh = bottomH;
                    } else {
                        // 侧面：柱面全景，u 环绕、v 从顶到底。
                        u = MathF.Atan2(dx, dz) / (MathF.PI * 2f) + 0.5f;
                        u -= MathF.Floor(u);
                        v = 0.5f - MathF.Asin(Math.Clamp(dy, -1f, 1f)) / MathF.PI;
                        src = side;
                        sw = sideW;
                        sh = sideH;
                    }

                    SampleBilinear(src, sw, sh, u, v, face is not (2 or 3), out byte r8, out byte g8, out byte b8, out byte a8);
                    int offset = (y * size + x) * 4;
                    texels[offset] = r8;
                    texels[offset + 1] = g8;
                    texels[offset + 2] = b8;
                    texels[offset + 3] = a8;
                }
            }

            var image = Image.CreateFromData(size, size, false, Image.Format.Rgba8, texels);
            if (image == null || image.IsEmpty()) {
                WarnOnce(resourceName, $"DdsTextureFactory: env cubemap face {face} build failed");
                return null;
            }
            image.GenerateMipmaps();
            images.Add(image);
        }

        var cubemap = new Cubemap();
        Error error = cubemap.CreateFromImages(images);
        if (error != Error.Ok) {
            WarnOnce(resourceName, $"DdsTextureFactory: env cubemap creation failed ({error})");
            cubemap.Dispose();
            return null;
        }
        cubemap.ResourceName = resourceName;
        _cubemapCache[resourceName] = cubemap;
        return cubemap;
    }

    /// <summary>标准差立方图 face 的 texel 方向（OpenGL/D3D 通用的 face 朝向）。</summary>
    static void Direction(int face, float s, float t, out float dx, out float dy, out float dz) {
        switch (face) {
            case 0: dx = 1f; dy = -t; dz = -s; break;   // +X
            case 1: dx = -1f; dy = -t; dz = s; break;   // -X
            case 2: dx = s; dy = 1f; dz = t; break;     // +Y
            case 3: dx = s; dy = -1f; dz = -t; break;   // -Y
            case 4: dx = s; dy = -t; dz = 1f; break;    // +Z
            default: dx = -s; dy = -t; dz = -1f; break; // -Z
        }
    }

    static Image? CreateSampleImage(DdsImageData? data, string key) {
        if (data == null || data.Data.Length == 0) {
            WarnOnce(key, $"DdsTextureFactory: missing env face DDS data ({key})");
            return null;
        }
        Image? image = CreateImage(data, key);
        if (image == null) {
            return null;
        }
        if (image.IsCompressed()) {
            Error decompress = image.Decompress();
            if (decompress != Error.Ok) {
                WarnOnce(key, $"DdsTextureFactory: env face decompress failed ({decompress})");
                return null;
            }
        }
        if (image.GetFormat() != Image.Format.Rgba8) {
            image.Convert(Image.Format.Rgba8);
        }
        return image;
    }

    /// <summary>双线性采样 RGBA8 图像（<paramref name="wrapU"/> = 柱面横向环绕）。</summary>
    static void SampleBilinear(byte[] pixels, int width, int height, float u, float v, bool wrapU,
        out byte r, out byte g, out byte b, out byte a) {
        float fx = u * width - 0.5f;
        float fy = v * height - 0.5f;
        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        float tx = fx - x0;
        float ty = fy - y0;
        int x1 = x0 + 1;
        int y1 = y0 + 1;
        if (wrapU) {
            x0 = Wrap(x0, width);
            x1 = Wrap(x1, width);
        } else {
            x0 = Math.Clamp(x0, 0, width - 1);
            x1 = Math.Clamp(x1, 0, width - 1);
        }
        y0 = Math.Clamp(y0, 0, height - 1);
        y1 = Math.Clamp(y1, 0, height - 1);

        int i00 = (y0 * width + x0) * 4;
        int i10 = (y0 * width + x1) * 4;
        int i01 = (y1 * width + x0) * 4;
        int i11 = (y1 * width + x1) * 4;
        r = Mix(pixels[i00], pixels[i10], pixels[i01], pixels[i11], tx, ty);
        g = Mix(pixels[i00 + 1], pixels[i10 + 1], pixels[i01 + 1], pixels[i11 + 1], tx, ty);
        b = Mix(pixels[i00 + 2], pixels[i10 + 2], pixels[i01 + 2], pixels[i11 + 2], tx, ty);
        a = Mix(pixels[i00 + 3], pixels[i10 + 3], pixels[i01 + 3], pixels[i11 + 3], tx, ty);
    }

    static int Wrap(int value, int size) => ((value % size) + size) % size;

    static byte Mix(byte c00, byte c10, byte c01, byte c11, float tx, float ty) {
        float top = c00 + (c10 - c00) * tx;
        float bottom = c01 + (c11 - c01) * tx;
        return (byte)Math.Clamp((int)MathF.Round(top + (bottom - top) * ty), 0, 255);
    }

    /// <summary>
    /// DDS 数据 → Godot <see cref="Image"/>（2D 纹理与立方体面共用）。
    ///
    /// <para><b>为什么要自己检查 mip 链长度。</b><see cref="Image.CreateFromData"/> 在
    /// <c>useMipmaps=true</c> 时要求 data 恰好是"完整 mip 链"（一直降到 1x1）的字节数；DDS 文件声明的
    /// mip 级数可能比 Godot 期望的少一级（真实案例：512² DXT5 带 9 级 / 349536 B，Godot 期望 10 级 /
    /// 349552 B），此时整张图创建失败、纹理丢失。链不完整时只加载第 0 级，压缩格式先解压，再用
    /// <see cref="Image.GenerateMipmaps"/> 重建完整链 —— 数据少一级不再等于整张纹理不可用。</para>
    /// </summary>
    static Image? CreateImage(DdsImageData data, string? resourceName) {
        if (data.Width <= 0 || data.Height <= 0) {
            WarnOnce(resourceName, $"DdsTextureFactory: invalid DDS dimensions ({Describe(data)})");
            return null;
        }

        int topLevelSize = MipLevelSize(data.Width, data.Height, data.Format);
        if (topLevelSize <= 0) {
            WarnOnce(resourceName, $"DdsTextureFactory: unsupported DDS format ({Describe(data)})");
            return null;
        }
        if (data.Data.Length < topLevelSize) {
            WarnOnce(resourceName, $"DdsTextureFactory: truncated DDS data ({Describe(data)})");
            return null;
        }

        bool completeMipChain = data.MipMapCount > 1 &&
            data.Data.Length == FullMipChainSize(data.Width, data.Height, data.Format);

        Image? image;
        if (completeMipChain) {
            image = CreateImageFromData(data, useMipmaps: true, data.Data);
        } else {
            // 只把第 0 级交给 Godot：它不接受比完整链短一截的 data。
            byte[] level0 = data.Data;
            if (level0.Length > topLevelSize) {
                level0 = new byte[topLevelSize];
                Array.Copy(data.Data, level0, topLevelSize);
            }
            image = CreateImageFromData(data, useMipmaps: false, level0);

            if (image != null && !image.IsEmpty() && data.MipMapCount > 1) {
                // 源 mip 链长度与 Godot 期望不符：丢弃它，解压（压缩格式不能直接生成 mip）后重建。
                if (image.IsCompressed()) {
                    Error decompress = image.Decompress();
                    if (decompress != Error.Ok) {
                        WarnOnce(resourceName,
                            $"DdsTextureFactory: decompress failed ({decompress}) ({Describe(data)})");
                        return null;
                    }
                }
                image.GenerateMipmaps();
            }
        }

        if (image == null || image.IsEmpty()) {
            WarnOnce(resourceName, $"DdsTextureFactory: Image.CreateFromData failed ({Describe(data)})");
            return null;
        }
        return image;
    }

    /// <summary>DDS 格式 → Godot <see cref="Image"/>（2D 纹理与立方体面共用同一套格式映射）。</summary>
    static Image? CreateImageFromData(DdsImageData data, bool useMipmaps, byte[] bytes) => data.Format switch {
        DdsPixelFormat.Dxt1 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Dxt1, bytes),
        DdsPixelFormat.Dxt3 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Dxt3, bytes),
        DdsPixelFormat.Dxt5 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Dxt5, bytes),
        DdsPixelFormat.Bc7 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.BptcRgba, bytes),
        // ETS2 材质链常见：BC4 = 单通道（粗糙度/遮罩），BC5 = 两通道（法线），R8 = 8 位单通道。
        // Godot 4.8 用 RGTC 承载 BC4/BC5，原生 VRAM 压缩，不做 CPU 解压。
        DdsPixelFormat.Bc4 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.RgtcR, bytes),
        DdsPixelFormat.Bc5 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.RgtcRg, bytes),
        DdsPixelFormat.R8 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.R8, bytes),
        DdsPixelFormat.Rgba8 => Image.CreateFromData(data.Width, data.Height, useMipmaps, Image.Format.Rgba8, bytes),
        _ => null,
    };

    /// <summary>
    /// 一级 mip 的字节数（0 = 不支持的格式）：DXT1/BC4 8 B/4×4 块，DXT3/5/BC5/BC7 16 B，
    /// RGBA8 4 B/像素，R8 1 B/像素。
    /// </summary>
    static int MipLevelSize(int width, int height, DdsPixelFormat format) {
        if (width <= 0 || height <= 0) {
            return 0;
        }
        switch (format) {
            case DdsPixelFormat.Dxt1:
            case DdsPixelFormat.Bc4:
            case DdsPixelFormat.Dxt3:
            case DdsPixelFormat.Dxt5:
            case DdsPixelFormat.Bc5:
            case DdsPixelFormat.Bc7:
                int blockSize = format is DdsPixelFormat.Dxt1 or DdsPixelFormat.Bc4 ? 8 : 16;
                int blocksW = Math.Max(1, (width + 3) / 4);
                int blocksH = Math.Max(1, (height + 3) / 4);
                return blocksW * blocksH * blockSize;
            case DdsPixelFormat.Rgba8:
                return width * height * 4;
            case DdsPixelFormat.R8:
                return width * height;
            default:
                return 0;
        }
    }

    /// <summary>Godot 期望的完整 mip 链字节数：每级 max(1, 宽高/2)，一直降到 1×1。</summary>
    static int FullMipChainSize(int width, int height, DdsPixelFormat format) {
        int total = 0;
        int w = width;
        int h = height;
        while (w > 0 && h > 0) {
            total += MipLevelSize(w, h, format);
            if (w == 1 && h == 1) {
                break;
            }
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
        }
        return total;
    }

    static string Describe(DdsImageData data) =>
        $"{data.Width}x{data.Height} {data.Format}, mips={data.MipMapCount}, bytes={data.Data.Length}";

    /// <summary>同一资源只告警一次：坏纹理可能在几千个材质里被反复请求。</summary>
    static void WarnOnce(string? key, string message) {
        if (key != null && !_warned.Add(key)) {
            return;
        }
        CoreLog.Warn(message);
    }
}
