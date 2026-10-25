using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.ConsoleUI;

/// <summary>
/// Runtime bitmap font for the debug console: parses <c>/system/font/default.font</c> through the
/// engine-independent <see cref="PrismBitmapFont"/> and builds a Godot texture from
/// <c>/system/font/default.dds</c> via <see cref="DdsFile"/> + <see cref="DdsTextureFactory"/>.
///
/// <para><b>Rendering strategy.</b> The console log and the minicon draw glyphs manually with
/// <see cref="CanvasItem.DrawTextureRectRegion"/>: the original <c>/system/font/default.font</c> is a
/// fixed 8×9 pixel font and manual drawing keeps the exact pixel look, per-line clipping and the
/// <c>**** more ****</c> row fully under our control. A runtime <see cref="FontFile"/> cache is also
/// built (one cache per requested pixel height) and exposed through <see cref="GetFont"/>, but this
/// Godot 4.8 beta's TextServer does not rasterise manually-filled bitmap font caches, so the
/// <see cref="Label"/> version row and the <see cref="LineEdit"/> input row default to
/// <see cref="ThemeDB.FallbackFont"/> instead (see <c>ConsolePanel.Relayout</c>). The manual glyph
/// data is still the fidelity path for the log and remains available if the engine starts rendering
/// the built caches.</para>
/// </summary>
public static class ConsoleBitmapFont {
    const string FontPath = "/system/font/default.font";
    const string AtlasPath = "/system/font/default.dds";
    const int DesignHeight = 768;

    static bool _attempted;
    static PrismBitmapFont? _metrics;
    static Texture2D? _atlas;
    static Vector2I _atlasSize;
    static readonly Dictionary<int, FontFile?> Fonts = new();

    /// <summary>Parsed glyph metrics, or null when the bitmap font could not be loaded.</summary>
    public static PrismBitmapFont? Metrics => _metrics;

    /// <summary>Atlas texture (null when unavailable).</summary>
    public static Texture2D? Atlas => _atlas;

    /// <summary>True when both the .font metrics and the .dds atlas are usable.</summary>
    public static bool Available => _metrics != null && _atlas != null;

    /// <summary>Design line height of the original font (<c>vert_span + line_spacing</c>, normally 9).</summary>
    public static int NativeLineHeight =>
        _metrics == null ? 9 : Math.Max(1, _metrics.VertSpan + _metrics.LineSpacing);

    /// <summary>Loads the font/atlas once; safe to call repeatedly (including headless).</summary>
    public static void EnsureLoaded() {
        if (_attempted) {
            return;
        }
        _attempted = true;
        try {
            if (!GamePaths.Vfs.Exists(FontPath)) {
                return;
            }
            _metrics = PrismBitmapFont.Load(FontPath);
            if (_metrics == null) {
                CoreLog.Warn($"[console] bitmap font '{FontPath}' could not be parsed; using theme font");
                return;
            }
            if (!GamePaths.Vfs.Exists(AtlasPath)) {
                CoreLog.Warn($"[console] bitmap font atlas '{AtlasPath}' is missing; using theme font");
                _metrics = null;
                return;
            }
            var dds = new DdsFile(AtlasPath);
            if (dds.Image == null) {
                _metrics = null;
                return;
            }
            _atlas = DdsTextureFactory.CreateTexture(dds.Image, "res://console/default-font");
            if (_atlas == null) {
                _metrics = null;
                return;
            }
            // DdsFile decodes the DDS with row 0 = first file row and then flips RGBA8 rows, which
            // is right for world textures but leaves this UI atlas upside-down relative to
            // default.font (whose glyph rectangles use the authored DDS top-left origin, y-down).
            // Flip it back once here so glyphs render upright for both the manual glyph drawing and
            // the hand-built FontFile caches below.
            Image? image = _atlas.GetImage();
            if (image == null || image.IsEmpty()) {
                _atlas = null;
                _metrics = null;
                return;
            }
            image.ClearMipmaps();
            image.FlipY();
            _atlas = ImageTexture.CreateFromImage(image);
            if (_atlas == null) {
                _metrics = null;
                return;
            }
            _atlasSize = image.GetSize();
            if (_atlasSize.X <= 0 || _atlasSize.Y <= 0) {
                _atlas = null;
                _metrics = null;
            }
        } catch (Exception e) {
            CoreLog.Warn($"[console] bitmap font load failed: {e.Message}");
            _metrics = null;
            _atlas = null;
        }
    }

    /// <summary>Forgets the loaded font/atlas/font caches (used by <c>g_ui_recache</c>).</summary>
    public static void Reload() {
        _attempted = false;
        _metrics = null;
        _atlas = null;
        _atlasSize = Vector2I.Zero;
        Fonts.Clear();
    }

    /// <summary>Viewport height to original design height ratio (1024×768 baseline).</summary>
    public static float ScaleForHeight(float viewportHeight) =>
        Mathf.Max(0.5f, viewportHeight / DesignHeight);

    /// <summary>Integer line height in pixels for the current viewport height.</summary>
    public static int LineHeightPixels(float viewportHeight) =>
        Mathf.Max(6, Mathf.RoundToInt(NativeLineHeight * ScaleForHeight(viewportHeight)));

    /// <summary>Pixel scale for a rounded line height (1 line = <see cref="NativeLineHeight"/> design px).</summary>
    public static float PixelScale(int lineHeightPixels) =>
        lineHeightPixels / (float)NativeLineHeight;

    /// <summary>
    /// Draws one line of bitmap text with its top-left at <paramref name="topLeft"/>. Does nothing
    /// when the bitmap font is unavailable (callers use <see cref="ThemeDB.FallbackFont"/> instead).
    /// </summary>
    public static void DrawText(CanvasItem canvas, Vector2 topLeft, string text, Color color,
        int lineHeightPixels) {
        if (canvas == null || _atlas == null || _metrics == null || string.IsNullOrEmpty(text)) {
            return;
        }
        float scale = PixelScale(lineHeightPixels);
        float penX = topLeft.X;
        foreach (char character in text) {
            int code = character;
            if (!_metrics.Glyphs.TryGetValue(code, out PrismGlyph glyph)) {
                penX += glyph.Advance > 0 ? glyph.Advance * scale : 4f * scale;
                continue;
            }
            if (glyph.Width > 0 && glyph.Height > 0) {
                var source = new Rect2(glyph.X, glyph.Y, glyph.Width, glyph.Height);
                if (FlipGlyphY) {
                    source.Position = new Vector2(glyph.X, _atlasSize.Y - glyph.Y - glyph.Height);
                }
                var destination = new Rect2(
                    penX + glyph.OffsetX * scale,
                    topLeft.Y + glyph.OffsetY * scale,
                    Mathf.Round(glyph.Width * scale),
                    Mathf.Round(glyph.Height * scale));
                canvas.DrawTextureRectRegion(_atlas, destination, source, color);
            }
            penX += glyph.Advance * scale;
        }
    }

    /// <summary>Width in pixels of <paramref name="text"/> at <paramref name="lineHeightPixels"/>.</summary>
    public static float MeasureWidth(string text, int lineHeightPixels) {
        if (_metrics == null || string.IsNullOrEmpty(text)) {
            return 0f;
        }
        float scale = PixelScale(lineHeightPixels);
        float width = 0f;
        foreach (char character in text) {
            if (_metrics.Glyphs.TryGetValue(character, out PrismGlyph glyph)) {
                width += glyph.Advance * scale;
            }
        }
        return width;
    }

    /// <summary>
    /// Returns a runtime <see cref="FontFile"/> whose cache size matches the viewport scale, or null
    /// when the bitmap font is unavailable or the engine refuses the hand-built cache. Kept as a
    /// fallback entry point: the current Godot build does not rasterise these manual caches for
    /// Label/LineEdit, so the console UI uses the theme font for those widgets by default.
    /// </summary>
    public static Font? GetFont(float viewportHeight) {
        EnsureLoaded();
        if (!Available) {
            return null;
        }
        int pixels = Mathf.Max(6, Mathf.RoundToInt(NativeLineHeight * ScaleForHeight(viewportHeight)));
        if (Fonts.TryGetValue(pixels, out FontFile? cached)) {
            return cached;
        }
        FontFile? built = BuildFont(pixels);
        Fonts[pixels] = built;
        return built;
    }

    static FontFile? BuildFont(int pixels) {
        if (_metrics == null || _atlas == null) {
            return null;
        }
        try {
            Image? image = _atlas.GetImage();
            if (image == null || image.IsEmpty()) {
                return null;
            }
            var font = new FontFile {
                FontName = "BusDriverConsoleBitmap",
                Antialiasing = TextServer.FontAntialiasing.None,
                SubpixelPositioning = TextServer.SubpixelPositioning.Disabled,
                GenerateMipmaps = false,
                MultichannelSignedDistanceField = false,
                AllowSystemFallback = true,
                // Hand-built caches are bitmap-font caches: without FixedSize the TextServer treats
                // this FontFile as an (empty) dynamic font and rasterises nothing.
                FixedSize = pixels,
                FixedSizeScaleMode = TextServer.FixedSizeScaleMode.Enabled,
            };

            var cacheSize = new Vector2I(pixels, 0);
            font.SetTextureImage(0, cacheSize, 0, image);

            float scale = pixels / (float)NativeLineHeight;
            float atlasWidth = _atlasSize.X;
            float atlasHeight = _atlasSize.Y;
            foreach (KeyValuePair<int, PrismGlyph> pair in _metrics.Glyphs) {
                int code = pair.Key;
                PrismGlyph glyph = pair.Value;
                float glyphY = FlipGlyphY ? atlasHeight - glyph.Y - glyph.Height : glyph.Y;
                var uv = new Rect2(glyph.X / atlasWidth, glyphY / atlasHeight,
                    glyph.Width / atlasWidth, glyph.Height / atlasHeight);
                font.SetGlyphUVRect(0, cacheSize, code, uv);
                font.SetGlyphSize(0, cacheSize, code,
                    new Vector2(glyph.Width * scale, glyph.Height * scale));
                font.SetGlyphAdvance(0, pixels, code, new Vector2(glyph.Advance * scale, 0f));
                // Font glyph offsets are relative to the baseline; the bitmap glyph offsets are
                // relative to the top of the line, so subtract the full ascent.
                font.SetGlyphOffset(0, cacheSize, code,
                    new Vector2(glyph.OffsetX * scale, glyph.OffsetY * scale - pixels));
            }
            font.SetCacheAscent(0, pixels, pixels);
            font.SetCacheDescent(0, pixels, 0f);
            font.SetCacheScale(0, pixels, 1f);
            return font;
        } catch (Exception e) {
            CoreLog.Warn($"[console] runtime bitmap FontFile build failed ({pixels}px): {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Atlas orientation is normalised in <see cref="EnsureLoaded"/> (the DDS is flipped back to the
    /// authored top-left/y-down orientation that <c>default.font</c> glyph rectangles use), so glyph
    /// rectangles are sampled directly.
    /// </summary>
    public const bool FlipGlyphY = false;

}
