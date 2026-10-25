using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.ConsoleUI;

/// <summary>
/// Console panel background. The original <c>console.sii</c> background is a
/// <c>ui::text</c> node using <c>console.mat</c> → <c>p3dlogo.tobj</c> → <c>p3dlogo.dds</c>
/// (128×128, alpha ≈182) tiled with <c>XSCALE=REPEAT YSCALE=REPEAT</c>. When the texture is
/// unavailable (no mounted game data) a uniform semi-transparent black <see cref="ColorRect"/>/draw
/// rectangle with the same alpha is used.
/// </summary>
public partial class ConsoleBackground : Control {
    const string TexturePath = "/system/console/p3dlogo.dds";

    /// <summary>Original texture alpha: 182/255.</summary>
    public const float BackgroundAlpha = 182f / 255f;

    Texture2D? _texture;
    bool _attempted;

    public override void _Ready() {
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
        TextureFilter = TextureFilterEnum.Linear;
        TextureRepeat = TextureRepeatEnum.Enabled;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        EnsureTexture();
    }

    void EnsureTexture() {
        if (_attempted) {
            return;
        }
        _attempted = true;
        try {
            if (!GamePaths.Vfs.Exists(TexturePath)) {
                return;
            }
            var dds = new DdsFile(TexturePath);
            if (dds.Image == null) {
                return;
            }
            Texture2D? texture = DdsTextureFactory.CreateTexture(dds.Image, "res://console/p3dlogo");
            if (texture == null) {
                return;
            }
            // Same DdsFile RGBA8 row flip as the font atlas: flip once so the logo tiles are
            // upright in the console panel.
            Image? image = texture.GetImage();
            if (image == null || image.IsEmpty()) {
                _texture = texture;
                return;
            }
            image.ClearMipmaps();
            image.FlipY();
            _texture = ImageTexture.CreateFromImage(image) ?? texture;
        } catch (Exception e) {
            CoreLog.Warn($"[console] background texture load failed: {e.Message}");
            _texture = null;
        }
    }

    /// <summary>Re-resolves the background texture (used by <c>g_ui_recache</c>).</summary>
    public void Reload() {
        _attempted = false;
        _texture = null;
        EnsureTexture();
        QueueRedraw();
    }

    public override void _Draw() {
        var fullRect = new Rect2(Vector2.Zero, Size);
        if (_texture == null) {
            DrawRect(fullRect, new Color(0f, 0f, 0f, BackgroundAlpha));
            return;
        }
        // Manual tiling: TextureRect would need an extra child node; the original repeats the
        // 128×128 texture across the whole panel. The DDS already contains alpha 182, so the tint
        // stays white.
        Vector2 textureSize = _texture.GetSize();
        if (textureSize.X <= 0f || textureSize.Y <= 0f) {
            DrawRect(fullRect, new Color(0f, 0f, 0f, BackgroundAlpha));
            return;
        }
        var tint = new Color(1f, 1f, 1f, 1f);
        for (float y = 0f; y < Size.Y; y += textureSize.Y) {
            for (float x = 0f; x < Size.X; x += textureSize.X) {
                DrawTextureRect(_texture, new Rect2(new Vector2(x, y), textureSize), false, tint);
            }
        }
    }
}
