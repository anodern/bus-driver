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
