using System;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Responsive UI metrics for the 1920×1080 design baseline (docs/ui-development-plan.md §3.1).
///
/// <para><b>Responsive plan A:</b> the UI is laid out in 1920×1080 design pixels; at runtime
/// <see cref="Scale"/> = <c>clamp(viewportHeight / 1080, 0.75, 2.0)</c> and every fixed size goes
/// through <see cref="Px(float)"/>. Controls still use anchors/containers for the layout itself, so
/// only font sizes, paddings and minimum sizes are scaled. Content scaling
/// (<c>display/window/stretch</c>) is <b>not</b> used: it is process-global and would also scale the
/// existing console/editor/vehicle HUD scenes.</para>
///
/// <para>Not a <see cref="Node"/>: <see cref="UiRoot"/> owns one instance, feeds it viewport sizes
/// and rebuilds the <see cref="Theme"/> when <see cref="Changed"/> fires.</para>
/// </summary>
public sealed class UiMetrics {
    /// <summary>Design height in pixels; width is implied by the viewport aspect ratio.</summary>
    public const float DesignHeight = 1080f;

    /// <summary>Lower clamp (4:3 / small windows).</summary>
    public const float MinScale = 0.75f;

    /// <summary>Upper clamp (4K).</summary>
    public const float MaxScale = 2.0f;

    // Refined Transit Cockpit typography scale @ 1920×1080 (still crisp at 0.75× 720p):
    // Hero 40 · Heading 28 · Title 20 · Body 17 · Small/Caption 14 · Micro 12.
    public const int HeroDesignSize = 40;
    public const int HeadingDesignSize = 28;
    public const int TitleDesignSize = 20;
    public const int BodyDesignSize = 17;
    public const int SmallDesignSize = 14;
    public const int MicroDesignSize = 12;

    float _scale = 1f;
    Vector2 _viewportSize = new(1920f, 1080f);

    /// <summary>Current UI scale factor (0.75 … 2.0).</summary>
    public float Scale => _scale;

    /// <summary>Last viewport size passed to <see cref="Update"/> (design-independent, real pixels).</summary>
    public Vector2 ViewportSize => _viewportSize;

    /// <summary>Raised whenever <see cref="Scale"/> or <see cref="ViewportSize"/> actually changed.</summary>
    public event Action? Changed;

    // Scaled integer font sizes (with readable floor for 720p CJK legibility).
    public int HeroFontSize => Mathf.Max(26, Px(HeroDesignSize));
    public int HeadingFontSize => Mathf.Max(20, Px(HeadingDesignSize));
    public int TitleFontSize => Mathf.Max(15, Px(TitleDesignSize));
    public int BodyFontSize => Mathf.Max(13, Px(BodyDesignSize));
    public int SmallFontSize => Mathf.Max(11, Px(SmallDesignSize));
    public int MicroFontSize => Mathf.Max(10, Px(MicroDesignSize));

    /// <summary>
    /// Recomputes <see cref="Scale"/> from the viewport size. Safe to call every frame: raises
    /// <see cref="Changed"/> only when the rounded scale or the viewport size changed.
    /// </summary>
    public void Update(Vector2 viewportSize) {
        float height = viewportSize.Y;
        bool valid = float.IsFinite(height) && height > 0f && float.IsFinite(viewportSize.X) &&
                     viewportSize.X > 0f;
        if (!valid) {
            viewportSize = new Vector2(1920f, 1080f);
            height = DesignHeight;
        }

        float scale = Mathf.Clamp(height / DesignHeight, MinScale, MaxScale);
        bool sizeChanged = !_viewportSize.IsEqualApprox(viewportSize);
        bool scaleChanged = Math.Abs(scale - _scale) > 0.0001f;
        _viewportSize = viewportSize;
        if (!sizeChanged && !scaleChanged) {
            return;
        }
        _scale = scale;
        Changed?.Invoke();
    }

    /// <summary>Design pixels → integer screen pixels at the current scale.</summary>
    public int Px(float designPx) => Mathf.RoundToInt(designPx * _scale);

    /// <summary>Design pixels → fractional screen pixels (only for sizes/positions that tolerate it).</summary>
    public float PxFloat(float designPx) => designPx * _scale;

    /// <summary>Design pixel size scaled as a <see cref="Vector2"/>.</summary>
    public Vector2 PxSize(float designWidth, float designHeight) =>
        new(PxFloat(designWidth), PxFloat(designHeight));
}
