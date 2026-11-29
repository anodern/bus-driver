using Godot;

namespace BusDriver.UI;

/// <summary>
/// Unified "Transit Cockpit" UI palette (carbon-slate surfaces + amber signal accents, aligned with
/// the V5 in-game HUD).
///
/// <para>The original 2007 <c>local_common.def</c> AARRGGBB constants (<c>Menu*</c>/<c>Hud*</c>) are
/// preserved for grep parity and reference; all player-facing widgets draw from the modern semantic
/// surface/border/text/signal tokens below so menus, overlays and the driving HUD speak one visual
/// language.</para>
/// </summary>
public static class UiPalette {
    // ---------------------------------------------------------------- original 2007 look tokens (reference)

    /// <summary><c>menu_clr:FF82604C</c> — original 2007 warm brown (retained for reference).</summary>
    public const uint MenuArgb = 0xFF82604C;

    /// <summary><c>menu_but_clr_n:FFFFFFFF</c> — original 2007 button white.</summary>
    public const uint MenuButtonNormalArgb = 0xFFFFFFFF;

    /// <summary><c>menu_font_clr:FF000000</c> — original 2007 black font.</summary>
    public const uint MenuFontArgb = 0xFF000000;

    /// <summary><c>hud_front_clr:FF82604C</c>.</summary>
    public const uint HudFrontArgb = 0xFF82604C;

    /// <summary><c>hud_barrel_clr:FFFFFFFF</c>.</summary>
    public const uint HudBarrelArgb = 0xFFFFFFFF;

    /// <summary><c>hud_back_clr:FF000000</c>.</summary>
    public const uint HudBackArgb = 0xFF000000;

    /// <summary><c>hud_font_clr:FF000000</c>.</summary>
    public const uint HudFontArgb = 0xFF000000;

    /// <summary><c>hud_bar_clr:FFE4C35E</c> — original schedule/loading gold (soul accent).</summary>
    public const uint HudBarArgb = 0xFFE4C35E;

    /// <summary><c>hud_progress_clr:FF009900</c> — original progress green.</summary>
    public const uint HudProgressArgb = 0xFF009900;

    /// <summary><c>hud_barrel_font_clr:FF4B3C2A</c>.</summary>
    public const uint HudBarrelFontArgb = 0xFF4B3C2A;

    // ---------------------------------------------------------------- legacy colour aliases

    public static readonly Color Menu = FromArgb(MenuArgb);
    public static readonly Color MenuButtonNormal = FromArgb(MenuButtonNormalArgb);
    public static readonly Color MenuFont = FromArgb(MenuFontArgb);
    public static readonly Color HudFront = FromArgb(HudFrontArgb);
    public static readonly Color HudBarrel = FromArgb(HudBarrelArgb);
    public static readonly Color HudBack = FromArgb(HudBackArgb);
    public static readonly Color HudFont = FromArgb(HudFontArgb);
    public static readonly Color HudBar = FromArgb(0xFFE7C15C);
    public static readonly Color HudProgress = FromArgb(0xFF5AC47B);
    public static readonly Color HudBarrelFont = FromArgb(HudBarrelFontArgb);

    // ---------------------------------------------------------------- Transit Cockpit surface elevation

    /// <summary>Deep carbon base backdrop behind full-screen menus.</summary>
    public static readonly Color SurfaceBase = FromArgb(0xFF0B0E12);

    /// <summary>Subtle radial highlight used on full-screen dark backdrops.</summary>
    public static readonly Color SurfaceBackdropGlow = FromArgb(0xFF151E28);

    /// <summary>Primary translucent slate panel (matches V5 HUD RouteAdvisorView).</summary>
    public static readonly Color SurfacePanel = new(0.067f, 0.082f, 0.106f, 0.94f);

    /// <summary>Opaque variant of <see cref="SurfacePanel"/> for popups/toolbars.</summary>
    public static readonly Color SurfacePanelSolid = FromArgb(0xFF12161C);

    /// <summary>Secondary elevated surface for cards, list rows and grouped sections.</summary>
    public static readonly Color SurfaceCard = FromArgb(0xFF192029);

    /// <summary>Hovered card/list row surface.</summary>
    public static readonly Color SurfaceCardHover = FromArgb(0xFF212A36);

    /// <summary>Third-level elevated surface for active controls, dropdowns and tooltips.</summary>
    public static readonly Color SurfaceElevated = FromArgb(0xFF252F3D);

    /// <summary>Recessed dark inset surface for text fields, preview stages and map canvases.</summary>
    public static readonly Color SurfaceInset = FromArgb(0xFF0D1116);

    /// <summary>Track colour for progress bars and sliders.</summary>
    public static readonly Color Track = FromArgb(0xFF2C3440);

    // ---------------------------------------------------------------- borders & hairlines

    /// <summary>1px structural hairline around panels and cards.</summary>
    public static readonly Color BorderSubtle = FromArgb(0xFF2A333F);

    /// <summary>Slightly brighter border for interactive controls and hover states.</summary>
    public static readonly Color BorderStrong = FromArgb(0xFF3E4B5C);

    /// <summary>Subtle internal divider line inside panels.</summary>
    public static readonly Color BorderDivider = FromArgb(0xFF222A34);

    // ---------------------------------------------------------------- accent & signal colours

    /// <summary>Primary amber signal accent (primary buttons, active bars, route highlight).</summary>
    public static readonly Color Accent = FromArgb(0xFFE7C15C);

    /// <summary>Brighter amber for hover/focus outlines.</summary>
    public static readonly Color AccentStrong = FromArgb(0xFFF3D37A);

    /// <summary>Deepened amber for pressed primary controls.</summary>
    public static readonly Color AccentPressed = FromArgb(0xFFC9A13F);

    /// <summary>Soft translucent amber wash for selected rows and active pills.</summary>
    public static readonly Color AccentWash = new(0.906f, 0.757f, 0.361f, 0.15f);

    /// <summary>Medium amber border tint for selected cards.</summary>
    public static readonly Color AccentBorder = new(0.906f, 0.757f, 0.361f, 0.65f);

    /// <summary>Success / on-time / bonus / hybrid signal green.</summary>
    public static readonly Color Success = FromArgb(0xFF5AC47B);

    /// <summary>Translucent success tint for positive badges.</summary>
    public static readonly Color SuccessWash = new(0.353f, 0.769f, 0.482f, 0.16f);

    /// <summary>Info / electric / telemetry signal cyan-blue.</summary>
    public static readonly Color Info = FromArgb(0xFF4FB6E8);

    /// <summary>Translucent info tint.</summary>
    public static readonly Color InfoWash = new(0.310f, 0.714f, 0.910f, 0.16f);

    /// <summary>Warning / restart-required / caution amber-orange.</summary>
    public static readonly Color Warning = FromArgb(0xFFE89A3C);

    /// <summary>Danger / penalty / error signal red.</summary>
    public static readonly Color Danger = FromArgb(0xFFE05A5A);

    /// <summary>Translucent danger tint.</summary>
    public static readonly Color DangerWash = new(0.878f, 0.353f, 0.353f, 0.16f);

    /// <summary>ETS2 / DLC source badge purple-slate accent.</summary>
    public static readonly Color SourceEts2 = FromArgb(0xFFA886E8);

    // ---------------------------------------------------------------- text hierarchy

    /// <summary>Primary high-contrast readable text on dark surfaces.</summary>
    public static readonly Color TextPrimary = FromArgb(0xFFEEF2F6);

    /// <summary>Secondary descriptive text and field labels.</summary>
    public static readonly Color TextSecondary = FromArgb(0xFF9CA6B2);

    /// <summary>Muted captions, hints, empty placeholders and metadata.</summary>
    public static readonly Color TextMuted = FromArgb(0xFF6B7684);

    /// <summary>Alias for readable text on dark backdrops.</summary>
    public static readonly Color TextOnDark = TextPrimary;

    /// <summary>High-contrast dark text placed inside filled amber primary buttons/badges.</summary>
    public static readonly Color TextOnAccent = FromArgb(0xFF121519);

    /// <summary>Disabled control text.</summary>
    public static readonly Color TextDisabled = FromArgb(0xFF525C68);

    // ---------------------------------------------------------------- control states (compat aliases)

    /// <summary>Default panel background (dark slate).</summary>
    public static readonly Color PanelBackground = SurfacePanel;

    /// <summary>Default panel border.</summary>
    public static readonly Color PanelBorder = BorderSubtle;

    /// <summary>Default secondary button surface.</summary>
    public static readonly Color ButtonNormal = FromArgb(0xFF1D242E);

    /// <summary>Default secondary button border.</summary>
    public static readonly Color ButtonBorder = BorderStrong;

    /// <summary>Secondary button hover background.</summary>
    public static readonly Color ButtonHover = FromArgb(0xFF26303E);

    /// <summary>Button pressed background.</summary>
    public static readonly Color ButtonPressed = Accent;

    /// <summary>Disabled button background.</summary>
    public static readonly Color ButtonDisabled = FromArgb(0xFF13181F);

    /// <summary>Full-screen menu backdrop.</summary>
    public static readonly Color Backdrop = SurfaceBase;

    /// <summary>Modal scrim behind pause/vehicle/result/highscore overlays.</summary>
    public static readonly Color Scrim = new(0.024f, 0.035f, 0.051f, 0.76f);

    /// <summary>Soft panel drop shadow.</summary>
    public static readonly Color Shadow = new(0f, 0f, 0f, 0.45f);

    /// <summary>Convert an AARRGGBB literal (original look-token layout) to a Godot colour.</summary>
    public static Color FromArgb(uint argb) => new(
        ((argb >> 16) & 0xFF) / 255f,
        ((argb >> 8) & 0xFF) / 255f,
        (argb & 0xFF) / 255f,
        ((argb >> 24) & 0xFF) / 255f);

    /// <summary>Copy of <paramref name="color"/> with a replaced alpha channel.</summary>
    public static Color WithAlpha(Color color, float alpha) => new(color.R, color.G, color.B, alpha);
}
