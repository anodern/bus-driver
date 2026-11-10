using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Runtime cache for original UI skins (docs/ui-development-plan.md §3.2): DDS textures are read
/// through <see cref="GamePaths.Vfs"/> (never the real filesystem), converted by
/// <see cref="DdsTextureFactory"/>, cached by game-relative path and optionally wrapped into
/// nine-slice <see cref="StyleBoxTexture"/>s.
///
/// <para>Loading follows the existing <c>ConsoleBackground</c> pattern: the VFS row order of the
/// original DDS assets is bottom-up, so the decoded image is flipped vertically once. Missing
/// resources return <c>null</c> (callers fall back to flat <see cref="StyleBoxFlat"/>s) and push a
/// single warning per path — M0 runs before the UI art is wired up, so "no texture" is normal.</para>
///
/// <para>Not a node: <see cref="UiRoot"/> owns one instance and passes it to screens when the
/// nine-slice skins are introduced in M1.</para>
/// </summary>
public sealed class UiTextureCache {
    readonly Dictionary<string, Texture2D?> _textures = new(StringComparer.Ordinal);
    readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    /// <summary>Number of cached entries (including cached misses, so the VFS is only probed once).</summary>
    public int Count => _textures.Count;

    /// <summary>Drops the cache; the textures themselves are released by Godot's ref-counting.</summary>
    public void Clear() {
        _textures.Clear();
        _warned.Clear();
    }

    /// <summary>
    /// Loads a DDS texture from the mounted game data. Returns <c>null</c> when the asset is absent,
    /// the VFS is not mounted yet, or the DDS cannot be decoded.
    /// </summary>
    public Texture2D? Load(string vfsPath) {
        if (string.IsNullOrWhiteSpace(vfsPath)) {
            return null;
        }
        string path = NormalizePath(vfsPath);
        if (_textures.TryGetValue(path, out Texture2D? cached)) {
            return cached;
        }

        Texture2D? texture = null;
        try {
            if (!GamePaths.Vfs.Exists(path)) {
                WarnOnce(path, $"UiTextureCache: '{path}' not found in the mounted game data " +
                               "(VFS may not be mounted yet). Using flat fallback.");
            } else {
                var dds = new DdsFile(path);
                if (dds.Image == null) {
                    WarnOnce(path, $"UiTextureCache: '{path}' contains no decodable DDS image.");
                } else {
                    texture = DdsTextureFactory.CreateTexture(dds.Image, ResourceName(path));
                    texture = FlipForUi(texture, path);
                }
            }
        } catch (Exception e) {
            texture = null;
            WarnOnce(path, $"UiTextureCache: loading '{path}' failed: {e.Message}");
        }

        _textures[path] = texture;
        return texture;
    }

    /// <summary>
    /// Builds a nine-slice style box from a DDS texture. The four margins are texture pixels, clamped
    /// so left+right (top+bottom) never exceed the texture size. Returns <c>null</c> when the texture
    /// is unavailable.
    /// </summary>
    public StyleBoxTexture? MakeNineSlice(string vfsPath, int left, int right, int top, int bottom) {
        Texture2D? texture = Load(vfsPath);
        if (texture == null) {
            return null;
        }

        int width = Mathf.Max(1, texture.GetWidth());
        int height = Mathf.Max(1, texture.GetHeight());
        int l = Mathf.Clamp(left, 0, width);
        int r = Mathf.Clamp(right, 0, width);
        int t = Mathf.Clamp(top, 0, height);
        int b = Mathf.Clamp(bottom, 0, height);
        if (l + r > width) {
            l = width / 2;
            r = width - l;
        }
        if (t + b > height) {
            t = height / 2;
            b = height - t;
        }

        var style = new StyleBoxTexture {
            Texture = texture,
            TextureMarginLeft = l,
            TextureMarginRight = r,
            TextureMarginTop = t,
            TextureMarginBottom = b,
            AxisStretchHorizontal = StyleBoxTexture.AxisStretchMode.Stretch,
            AxisStretchVertical = StyleBoxTexture.AxisStretchMode.Stretch,
        };
        return style;
    }

    /// <summary>
    /// Loads the first decoded texture of an original <c>.mat</c> material (for example
    /// <c>/material/ui/frame/c01.mat</c>) through the VFS. Materials wrap a <c>.tobj</c> texture object
    /// which in turn decodes the DDS, so callers get the same pixels the original renderer used.
    /// Returns <c>null</c> when the VFS is not mounted yet, the material/its texture is absent, or
    /// decoding fails — callers then fall back to <see cref="StyleBoxFlat"/> skins. Never touches the
    /// real filesystem.
    /// </summary>
    public Texture2D? LoadMaterialTexture(string matPath) {
        if (string.IsNullOrWhiteSpace(matPath)) {
            return null;
        }
        string path = NormalizePath(matPath);
        string key = "mat:" + path;
        if (_textures.TryGetValue(key, out Texture2D? cached)) {
            return cached;
        }

        Texture2D? texture = null;
        try {
            if (!GamePaths.Vfs.Exists(path)) {
                WarnOnce(key, $"UiTextureCache: material '{path}' not found in the mounted game data " +
                              "(VFS may not be mounted yet). Using flat fallback.");
            } else {
                // Parse the material/tobj metadata first and only decode DDS files that really exist in
                // the VFS. Some shipped tobjs carry a stale texture path (e.g.
                // /material/ui/brand_/brand.tobj points at /material/ui/brand/brand.dds while the asset
                // sits next to the material), and decoding them directly spams ERROR/FileNotFound logs.
                var mat = new MatFile(path, loadTextures: false);
                for (int i = 0; i < mat.texturePaths.Length && texture == null; i++) {
                    texture = TryLoadTobjFace(mat.texturePaths[i], path);
                }
                if (texture == null) {
                    WarnOnce(key, $"UiTextureCache: material '{path}' references no decodable texture.");
                }
            }
        } catch (Exception e) {
            texture = null;
            WarnOnce(key, $"UiTextureCache: loading material '{path}' failed: {e.Message}");
        }

        _textures[key] = texture;
        return texture;
    }

    /// <summary>
    /// Decodes the first existing DDS face of a <c>.tobj</c> referenced by <paramref name="matPath"/>.
    /// When the tobj's recorded path is stale, falls back to a sibling <c>.dds</c> next to the material
    /// (the shipped data layout puts the image beside the <c>.mat</c>).
    /// </summary>
    Texture2D? TryLoadTobjFace(string tobjPath, string matPath) {
        try {
            var tobj = new TobjFile(NormalizePath(tobjPath), loadImages: false);
            foreach (string facePath in tobj.Paths) {
                string face = NormalizePath(facePath);
                if (!GamePaths.Vfs.Exists(face)) {
                    continue;
                }
                Texture2D? loaded = Load(face);
                if (loaded != null) {
                    return loaded;
                }
            }
        } catch (Exception e) {
            WarnOnce("tobj:" + tobjPath, $"UiTextureCache: parsing '{tobjPath}' failed: {e.Message}");
        }

        string sibling = SiblingDdsPath(matPath);
        return GamePaths.Vfs.Exists(sibling) ? Load(sibling) : null;
    }

    /// <summary>
    /// Same colour converted once, cached under <paramref name="vfsPath"/>: a cheap way to build a
    /// tinted nine-slice for a second button state without decoding the DDS again.
    /// </summary>
    public StyleBoxFlat? MakeFlat(string vfsPath, Color background, Color border, int borderWidth,
        int radius, int padX, int padY) {
        if (string.IsNullOrWhiteSpace(vfsPath)) {
            return null;
        }
        var box = new StyleBoxFlat {
            BgColor = background,
            BorderColor = border,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };
        if (borderWidth > 0) {
            box.SetBorderWidthAll(borderWidth);
        }
        if (radius > 0) {
            box.SetCornerRadiusAll(radius);
        }
        return box;
    }

    // ---------------------------------------------------------------- helpers

    static Texture2D? FlipForUi(Texture2D? texture, string path) {
        if (texture == null) {
            return null;
        }
        try {
            Image? image = texture.GetImage();
            if (image == null || image.IsEmpty()) {
                return texture;
            }
            if (image.IsCompressed() && image.Decompress() != Error.Ok) {
                return texture;
            }
            image.ClearMipmaps();
            image.FlipY();
            return ImageTexture.CreateFromImage(image) ?? texture;
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiTextureCache: flip failed for '{path}': {e.Message}");
            return texture;
        }
    }

    void WarnOnce(string key, string message) {
        if (_warned.Add(key)) {
            GD.PushWarning("[ui] " + message);
        }
    }

    static string ResourceName(string path) => "ui:" + path.TrimStart('/');

    /// <summary>Game-relative <c>.dds</c> path next to a <c>.mat</c> (used when a tobj path is stale).</summary>
    static string SiblingDdsPath(string matPath) {
        int slash = matPath.LastIndexOf('/');
        string dir = slash >= 0 ? matPath[..(slash + 1)] : "/";
        string file = slash >= 0 ? matPath[(slash + 1)..] : matPath;
        int dot = file.LastIndexOf('.');
        string stem = dot > 0 ? file[..dot] : file;
        return dir + stem + ".dds";
    }

    /// <summary>Normalises VFS paths to the leading-slash form used by the original game data.</summary>
    static string NormalizePath(string path) {
        string normalized = path.Replace('\\', '/').Trim();
        if (normalized.StartsWith("res://", StringComparison.Ordinal) ||
            normalized.StartsWith("user://", StringComparison.Ordinal)) {
            return normalized;
        }
        if (!normalized.StartsWith('/')) {
            normalized = "/" + normalized;
        }
        return normalized;
    }
}
