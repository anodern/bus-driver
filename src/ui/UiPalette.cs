using Godot;

namespace BusDriver.UI;

/// <summary>
/// UI colours. The <c>Menu*</c>/<c>Hud*</c> values are the original look tokens from
/// <c>base/script/local_common.def</c> (AARRGGBB), kept as <c>uint</c> constants so they can be
/// grepped against the original data and re-derived later (docs/ui-development-plan.md §4.2 point 3:
/// look tokens are not translated, they live here).
///
/// <para>The remaining constants (accent/text/panel/button states) are this port's own tokens; they
/// are deliberately few so a later pass can replace them with the original nine-slice skins
/// (<see cref="UiTextureCache"/>) without touching every screen.</para>
/// </summary>
public static class UiPalette {
    // ---------------------------------------------------------------- original look tokens

    /// <summary><c>menu_clr:FF82604C</c> — menu background / HUD front colour (opaque warm brown).</summary>
    public const uint MenuArgb = 0xFF82604C;

    /// <summary><c>menu_but_clr_n:FFFFFFFF</c> — menu button normal state (white).</summary>
    public const uint MenuButtonNormalArgb = 0xFFFFFFFF;

    /// <summary><c>menu_font_clr:FF000000</c> — menu text.</summary>
    public const uint MenuFontArgb = 0xFF000000;

    /// <summary><c>hud_front_clr:FF82604C</c>.</summary>
    public const uint HudFrontArgb = 0xFF82604C;

    /// <summary><c>hud_barrel_clr:FFFFFFFF</c>.</summary>
    public const uint HudBarrelArgb = 0xFFFFFFFF;

    /// <summary><c>hud_back_clr:FF000000</c>.</summary>
    public const uint HudBackArgb = 0xFF000000;

    /// <summary><c>hud_font_clr:FF000000</c>.</summary>
    public const uint HudFontArgb = 0xFF000000;

    /// <summary><c>hud_bar_clr:FFE4C35E</c> — schedule/loading bar gold.</summary>
    public const uint HudBarArgb = 0xFFE4C35E;

    /// <summary><c>hud_progress_clr:FF009900</c> — progress green.</summary>
    public const uint HudProgressArgb = 0xFF009900;

    /// <summary><c>hud_barrel_font_clr:FF4B3C2A</c> — text on the white barrel (documented in §4.2).</summary>
    public const uint HudBarrelFontArgb = 0xFF4B3C2A;

    // ---------------------------------------------------------------- derived / port tokens

    public static readonly Color Menu = FromArgb(MenuArgb);
    public static readonly Color MenuButtonNormal = FromArgb(MenuButtonNormalArgb);
    public static readonly Color MenuFont = FromArgb(MenuFontArgb);
    public static readonly Color HudFront = FromArgb(HudFrontArgb);
    public static readonly Color HudBarrel = FromArgb(HudBarrelArgb);
    public static readonly Color HudBack = FromArgb(HudBackArgb);
    public static readonly Color HudFont = FromArgb(HudFontArgb);
    public static readonly Color HudBar = FromArgb(HudBarArgb);
    public static readonly Color HudProgress = FromArgb(HudProgressArgb);
    public static readonly Color HudBarrelFont = FromArgb(HudBarrelFontArgb);

    /// <summary>Accent for focus/hover/selection; the original gold bar colour.</summary>
    public static readonly Color Accent = HudBar;

    /// <summary>Brighter accent for focus outlines (gold lightened).</summary>
    public static readonly Color AccentStrong = FromArgb(0xFFFFD977);

    /// <summary>Danger/error text (settlement/validation screens).</summary>
    public static readonly Color Danger = FromArgb(0xFFB03030);

    /// <summary>Success text.</summary>
    public static readonly Color Success = HudProgress;

    /// <summary>Primary readable text on light panels (slightly softened black).</summary>
    public static readonly Color TextPrimary = FromArgb(0xFF1E1712);

    /// <summary>Secondary/muted text.</summary>
    public static readonly Color TextMuted = FromArgb(0xFF6B5B4C);

    /// <summary>Text on dark backdrops.</summary>
    public static readonly Color TextOnDark = FromArgb(0xFFF5EFE4);

    /// <summary>Text inside a filled accent button.</summary>
    public static readonly Color TextOnAccent = MenuFont;

    /// <summary>Translucent cream panel over the menu backdrop.</summary>
    public static readonly Color PanelBackground = FromArgb(0xF2F7F2E7);

    /// <summary>Panel border: the original dark HUD barrel brown.</summary>
    public static readonly Color PanelBorder = HudBarrelFont;

    /// <summary>Button border (same dark brown family).</summary>
    public static readonly Color ButtonBorder = HudBarrelFont;

    /// <summary>Button hover background: warm off-white.</summary>
    public static readonly Color ButtonHover = FromArgb(0xFFF0DFAE);

    /// <summary>Button pressed background: the gold accent.</summary>
    public static readonly Color ButtonPressed = Accent;

    /// <summary>Disabled button background.</summary>
    public static readonly Color ButtonDisabled = FromArgb(0xFF8C8478);

    /// <summary>Disabled text.</summary>
    public static readonly Color TextDisabled = FromArgb(0xFF5A5248);

    /// <summary>Full-screen menu backdrop (darkened menu brown).</summary>
    public static readonly Color Backdrop = FromArgb(0xFF2E231C);

    /// <summary>Modal scrim for pause/confirm overlays.</summary>
    public static readonly Color Scrim = new(0f, 0f, 0f, 0.55f);

    /// <summary>Convert an AARRGGBB literal (original look-token layout) to a Godot colour.</summary>
    public static Color FromArgb(uint argb) => new(
        ((argb >> 16) & 0xFF) / 255f,
        ((argb >> 8) & 0xFF) / 255f,
        (argb & 0xFF) / 255f,
        ((argb >> 24) & 0xFF) / 255f);

    /// <summary>Copy of <paramref name="color"/> with a replaced alpha channel.</summary>
    public static Color WithAlpha(Color color, float alpha) => new(color.R, color.G, color.B, alpha);
}
