using System;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Builds the local UI <see cref="Theme"/> in code (docs/ui-development-plan.md §3.2/§4.4). The theme
/// is assigned to the <see cref="UiRoot"/> control only; the project-wide
/// <c>gui/theme/custom</c> is never touched, so the debug console, editor HUD and vehicle dashboard
/// keep their own look.
///
/// <para><b>Fonts.</b> <c>assets/ui/fonts/NotoSans-Regular.ttf</c> is loaded from its raw bytes into
/// a runtime <see cref="FontFile"/> (works without an import step) and becomes
/// <see cref="Theme.DefaultFont"/>; the CJK subset <c>NotoSansSC-Regular.otf</c> is chained through
/// <see cref="Font.Fallbacks"/>. If an asset is missing (e.g. a checkout before the font task lands)
/// the factory falls back to <see cref="SystemFont"/> with platform font names and pushes a warning —
/// it never throws and never edits ProjectSettings.</para>
/// </summary>
public static class UiThemeFactory {
    /// <summary>Latin/Greek/Cyrillic IV font (SIL OFL, built by the font tooling task).</summary>
    public const string LatinFontPath = "res://assets/ui/fonts/NotoSans-Regular.ttf";

    /// <summary>CJK subset fallback font (SIL OFL).</summary>
    public const string CjkFontPath = "res://assets/ui/fonts/NotoSansSC-Regular.otf";

    /// <summary>System font candidates for the Latin/fallback role (only used when the asset is absent).</summary>
    static readonly string[] LatinSystemFontNames = { "Noto Sans", "Segoe UI", "Arial" };

    /// <summary>System font candidates for the CJK role (only used when the asset is absent).</summary>
    static readonly string[] CjkSystemFontNames =
        { "Noto Sans SC", "Microsoft YaHei UI", "Microsoft YaHei", "SimSun", "Noto Sans CJK SC" };

    /// <summary>True when the previous <see cref="Build"/> loaded the Latin font from its asset file.</summary>
    public static bool LastBuildLatinFontLoaded { get; private set; }

    /// <summary>True when the previous <see cref="Build"/> loaded the CJK font from its asset file.</summary>
    public static bool LastBuildCjkFontLoaded { get; private set; }

    /// <summary>True when the previous <see cref="Build"/> had to fall back to a <see cref="SystemFont"/>.</summary>
    public static bool LastBuildUsedSystemFallback { get; private set; }

    /// <summary>Builds the complete UI theme for the given metrics snapshot.</summary>
    public static Theme Build(UiMetrics metrics) {
        ArgumentNullException.ThrowIfNull(metrics);

        LastBuildLatinFontLoaded = false;
        LastBuildCjkFontLoaded = false;
        LastBuildUsedSystemFallback = false;

        Font? latin = LoadFontAsset(LatinFontPath, "Latin/Greek/Cyrillic", out bool latinLoaded);
        LastBuildLatinFontLoaded = latinLoaded;
        Font? cjk = LoadFontAsset(CjkFontPath, "CJK", out bool cjkLoaded);
        LastBuildCjkFontLoaded = cjkLoaded;

        if (latin == null) {
            latin = CreateSystemFont(LatinSystemFontNames) ?? ThemeDB.FallbackFont;
            LastBuildUsedSystemFallback = true;
            GD.PushWarning($"[ui] '{LatinFontPath}' unavailable; using a system font for the UI. " +
                           "Rendering will differ between machines.");
        }

        // Absolute last resort: a plain SystemFont with the engine default names.
        Font resolvedLatin = latin ?? new SystemFont { AllowSystemFallback = true };

        if (cjk != null && !ReferenceEquals(cjk, resolvedLatin)) {
            var fallbacks = new Godot.Collections.Array<Font> { cjk };
            resolvedLatin.Fallbacks = fallbacks;
        }

        var theme = new Theme {
            DefaultFont = resolvedLatin,
            DefaultFontSize = metrics.BodyFontSize,
        };

        BuildFonts(theme, metrics);
        BuildButtons(theme, metrics);
        BuildPanels(theme, metrics);
        BuildVariations(theme, metrics);
        BuildContainers(theme, metrics);
        return theme;
    }

    // ---------------------------------------------------------------- fonts

    /// <summary>
    /// Loads a font from <c>res://</c> raw bytes (no import needed) with a
    /// <see cref="ResourceLoader"/> fallback when the raw read fails.
    /// </summary>
    static Font? LoadFontAsset(string resPath, string role, out bool loaded) {
        loaded = false;
        if (!Godot.FileAccess.FileExists(resPath)) {
            GD.PushWarning($"[ui] Font asset '{resPath}' ({role}) not found; the UI will use a system " +
                           "font fallback for that role.");
            return null;
        }

        try {
            byte[]? bytes = Godot.FileAccess.GetFileAsBytes(resPath);
            if (bytes is { Length: > 0 }) {
                var font = new FontFile {
                    Data = bytes,
                    AllowSystemFallback = true,
                };
                loaded = true;
                return font;
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui] Font '{resPath}' raw-byte load failed ({e.Message}); trying GD.Load.");
        }

        if (ResourceLoader.Exists(resPath)) {
            try {
                FontFile? imported = ResourceLoader.Load<FontFile>(resPath);
                if (imported != null) {
                    imported.AllowSystemFallback = true;
                    loaded = true;
                    return imported;
                }
            } catch (Exception e) {
                GD.PushWarning($"[ui] Font '{resPath}' GD.Load failed ({e.Message}).");
            }
        }

        GD.PushWarning($"[ui] Font '{resPath}' ({role}) could not be loaded; falling back to a system font.");
        return null;
    }

    static Font? CreateSystemFont(string[] names) {
        try {
            return new SystemFont {
                FontNames = names,
                AllowSystemFallback = true,
            };
        } catch (Exception e) {
            GD.PushWarning($"[ui] SystemFont creation failed ({e.Message}).");
            return null;
        }
    }

    // ---------------------------------------------------------------- theme sections

    static void BuildFonts(Theme theme, UiMetrics metrics) {
        theme.SetColor("font_color", "Label", UiPalette.TextPrimary);
        theme.SetFontSize("font_size", "Label", metrics.BodyFontSize);
        theme.SetColor("font_shadow_color", "Label", Colors.Transparent);
        theme.SetConstant("line_spacing", "Label", 0);

        theme.SetColor("default_color", "RichTextLabel", UiPalette.TextPrimary);
        theme.SetFontSize("normal_font_size", "RichTextLabel", metrics.BodyFontSize);
        theme.SetFontSize("bold_font_size", "RichTextLabel", metrics.BodyFontSize);
        theme.SetFontSize("italics_font_size", "RichTextLabel", metrics.BodyFontSize);
        theme.SetFontSize("mono_font_size", "RichTextLabel", metrics.BodyFontSize);
        theme.SetConstant("line_separation", "RichTextLabel", 0);
    }

    static void BuildButtons(Theme theme, UiMetrics metrics) {
        int radius = metrics.Px(8);
        int border = Mathf.Max(1, metrics.Px(2));
        int padX = metrics.Px(22);
        int padY = metrics.Px(10);

        theme.SetFontSize("font_size", "Button", metrics.BodyFontSize);
        theme.SetColor("font_color", "Button", UiPalette.MenuFont);
        theme.SetColor("font_hover_color", "Button", UiPalette.MenuFont);
        theme.SetColor("font_pressed_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("font_focus_color", "Button", UiPalette.MenuFont);
        theme.SetColor("font_disabled_color", "Button", UiPalette.TextDisabled);
        theme.SetConstant("outline_size", "Button", 0);

        theme.SetStylebox("normal", "Button",
            Box(UiPalette.MenuButtonNormal, UiPalette.ButtonBorder, border, radius, padX, padY));
        theme.SetStylebox("hover", "Button",
            Box(UiPalette.ButtonHover, UiPalette.ButtonBorder, border, radius, padX, padY));
        theme.SetStylebox("pressed", "Button",
            Box(UiPalette.ButtonPressed, UiPalette.ButtonBorder, border, radius, padX, padY));
        theme.SetStylebox("disabled", "Button",
            Box(UiPalette.ButtonDisabled, UiPalette.ButtonBorder, border, radius, padX, padY));
        // Focus ring is drawn as a thin accent border over a transparent body.
        theme.SetStylebox("focus", "Button",
            Box(Colors.Transparent, UiPalette.AccentStrong, Mathf.Max(2, border), radius, 0, 0));
    }

    static void BuildPanels(Theme theme, UiMetrics metrics) {
        int radius = metrics.Px(10);
        int border = Mathf.Max(1, metrics.Px(2));
        StyleBoxFlat panel = Box(UiPalette.PanelBackground, UiPalette.PanelBorder, border, radius,
            metrics.Px(28), metrics.Px(24));
        theme.SetStylebox("panel", "Panel", panel);
        theme.SetStylebox("panel", "PanelContainer", panel);

        theme.SetStylebox("panel", "PopupPanel",
            Box(UiPalette.PanelBackground, UiPalette.PanelBorder, border, radius,
                metrics.Px(16), metrics.Px(12)));

        int line = Mathf.Max(1, metrics.Px(2));
        theme.SetStylebox("separator", "HSeparator",
            Line(UiPalette.PanelBorder, line, horizontal: true));
        theme.SetStylebox("separator", "VSeparator",
            Line(UiPalette.PanelBorder, line, horizontal: false));
        theme.SetConstant("separation", "HSeparator", metrics.Px(8));
        theme.SetConstant("separation", "VSeparator", metrics.Px(8));
    }

    static void BuildVariations(Theme theme, UiMetrics metrics) {
        // MenuTitle: screen headings (48 design px).
        theme.SetTypeVariation("MenuTitle", "Label");
        theme.SetFontSize("font_size", "MenuTitle", metrics.HeadingFontSize);
        theme.SetColor("font_color", "MenuTitle", UiPalette.TextPrimary);

        // MenuSubtitle: secondary heading line.
        theme.SetTypeVariation("MenuSubtitle", "Label");
        theme.SetFontSize("font_size", "MenuSubtitle", metrics.TitleFontSize);
        theme.SetColor("font_color", "MenuSubtitle", UiPalette.TextMuted);

        // SmallLabel: captions/hints (22 design px).
        theme.SetTypeVariation("SmallLabel", "Label");
        theme.SetFontSize("font_size", "SmallLabel", metrics.SmallFontSize);
        theme.SetColor("font_color", "SmallLabel", UiPalette.TextMuted);

        // HudLabel: in-game HUD text.
        theme.SetTypeVariation("HudLabel", "Label");
        theme.SetFontSize("font_size", "HudLabel", metrics.BodyFontSize);
        theme.SetColor("font_color", "HudLabel", UiPalette.HudFont);
        theme.SetColor("font_outline_color", "HudLabel", UiPalette.HudBarrel);

        // HudNumber: numeric readouts (26 design px, §4.4).
        theme.SetTypeVariation("HudNumber", "Label");
        theme.SetFontSize("font_size", "HudNumber", metrics.TitleFontSize);
        theme.SetColor("font_color", "HudNumber", UiPalette.HudFont);

        // DangerText: warnings/errors on panels.
        theme.SetTypeVariation("DangerText", "Label");
        theme.SetFontSize("font_size", "DangerText", metrics.BodyFontSize);
        theme.SetColor("font_color", "DangerText", UiPalette.Danger);
    }

    static void BuildContainers(Theme theme, UiMetrics metrics) {
        theme.SetConstant("separation", "VBoxContainer", metrics.Px(18));
        theme.SetConstant("separation", "HBoxContainer", metrics.Px(14));
        theme.SetConstant("separation", "GridContainer", metrics.Px(10));
        theme.SetConstant("h_separation", "GridContainer", metrics.Px(14));
        theme.SetConstant("v_separation", "GridContainer", metrics.Px(10));

        int margin = metrics.Px(24);
        theme.SetConstant("margin_left", "MarginContainer", margin);
        theme.SetConstant("margin_right", "MarginContainer", margin);
        theme.SetConstant("margin_top", "MarginContainer", margin);
        theme.SetConstant("margin_bottom", "MarginContainer", margin);
    }

    // ---------------------------------------------------------------- stylebox helpers

    static StyleBoxFlat Box(Color background, Color borderColor, int borderWidth, int radius, int padX,
        int padY) {
        var box = new StyleBoxFlat {
            BgColor = background,
            BorderColor = borderColor,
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

    static StyleBoxLine Line(Color color, int thickness, bool horizontal) => new() {
        Color = color,
        Thickness = thickness,
        Vertical = !horizontal,
    };
}
