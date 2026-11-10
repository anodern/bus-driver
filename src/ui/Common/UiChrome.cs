using Godot;

namespace BusDriver.UI;

/// <summary>Panel flavour: the brown menu panel or the slightly lighter dialog panel.</summary>
public enum UiChromeFlavor {
    Menu,
    Dialog,
}

/// <summary>
/// Shared look composition for the M1 menus (docs/ui-development-plan.md §3.2, §5 M1): original
/// "warm brown panel + white barrel + gold frame" chrome assembled from plain Godot <see cref="Control"/>
/// nodes at runtime.
///
/// <para>Every skin is first attempted through <see cref="UiTextureCache.LoadMaterialTexture"/> using the
/// original 2007 materials (<c>/material/ui/white.mat</c>, <c>/material/ui/frame/*.mat</c>). The button
/// barrels follow <c>base/def/ui/btn.def</c> instead of using a texture plate: a white plate with
/// <c>menu_clr</c> frame lines and black <c>middle.font</c> text. When the VFS is not mounted or an asset
/// is missing the helper silently falls back to <see cref="StyleBoxFlat"/>s built from
/// <see cref="UiPalette"/>, so menus render in M0-style flat colours instead of throwing. No global theme
/// or ProjectSettings entry is touched.</para>
///
/// <para>All sizes are design pixels scaled by <see cref="UiMetrics"/> so the chrome tracks the
/// viewport-derived scale.</para>
/// </summary>
public static class UiChrome {
    // Original 2007 material paths (VFS-relative, leading slash).
    public const string WhiteMaterial = "/material/ui/white.mat";
    public const string FrameCornerMaterial = "/material/ui/frame/corner.mat";
    public const string BrandMaterial = "/material/ui/brand_/brand.mat";

    // Design-pixel metrics of the chrome itself (scaled through UiMetrics.Px).
    const int PanelPaddingDesign = 32;
    const int PanelRadiusDesign = 4;
    const int BorderWidthDesign = 2;
    const int CornerSizeDesign = 18;
    const int ButtonHeightDesign = 72;
    const int BannerHeightDesign = 52;

    /// <summary>
    /// Builds the brown menu/dialog panel: a <see cref="Panel"/> with the original white-barrel material
    /// tinted brown (or a flat <see cref="UiPalette.Menu"/> box), a gold frame overlay and four corner
    /// ornaments when the frame materials are available. Children are not laid out by the panel itself —
    /// use <see cref="MakePanelBody"/> for the padded content column.
    /// </summary>
    public static Panel MakePanel(UiTextureCache? textures, UiMetrics metrics, UiChromeFlavor flavor = UiChromeFlavor.Menu) {
        Color fill = flavor == UiChromeFlavor.Dialog ? UiPalette.PanelBackground : UiPalette.Menu;
        var panel = new Panel {
            MouseFilter = Control.MouseFilterEnum.Stop,
            ClipContents = false,
        };
        panel.AddThemeStyleboxOverride("panel", MakePanelBox(textures, metrics, fill));
        AddFrame(panel, textures, metrics);
        return panel;
    }

    /// <summary>Vertical content column filling the panel with the chrome's standard design padding.</summary>
    public static VBoxContainer MakePanelBody(UiMetrics metrics, int paddingPx = PanelPaddingDesign, int separationPx = 16) {
        var body = new VBoxContainer {
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        body.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        int pad = metrics.Px(paddingPx);
        body.OffsetLeft = pad;
        body.OffsetTop = pad;
        body.OffsetRight = -pad;
        body.OffsetBottom = -pad;
        body.AddThemeConstantOverride("separation", metrics.Px(separationPx));
        return body;
    }

    /// <summary>
    /// White barrel banner used for screen/panel headings (original <c>hud_barrel_clr</c> plate with black
    /// text). Keeps a fixed design height so stacked banners line up between panels;
    /// <paramref name="primary"/> tints the plate gold.
    /// </summary>
    public static PanelContainer MakeBanner(UiMetrics metrics, string text, HorizontalAlignment alignment = HorizontalAlignment.Center, bool primary = false) {
        Color plate = primary ? UiPalette.HudBar : UiPalette.MenuButtonNormal;
        var banner = new PanelContainer {
            CustomMinimumSize = new Vector2(0, metrics.Px(BannerHeightDesign)),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        var box = new StyleBoxFlat {
            BgColor = plate,
            ContentMarginLeft = metrics.Px(18),
            ContentMarginRight = metrics.Px(18),
            ContentMarginTop = metrics.Px(6),
            ContentMarginBottom = metrics.Px(6),
        };
        box.SetBorderWidthAll(metrics.Px(BorderWidthDesign));
        box.BorderColor = UiPalette.HudBarrelFont;
        banner.AddThemeStyleboxOverride("panel", box);

        var label = new Label {
            Text = text,
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.Word,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeColorOverride("font_color", UiPalette.MenuFont);
        label.AddThemeFontSizeOverride("font_size", metrics.TitleFontSize);
        banner.AddChild(label);
        return banner;
    }

    /// <summary>
    /// Standard barrel button following <c>btn.def</c>: white plate, <c>menu_clr</c> frame lines and black
    /// text; hover/focus uses the pale-gold (<c>focused</c>) tint and pressed the darker gold plate. The
    /// caller supplies the (already localized) label and the action.
    /// </summary>
    public static Button MakeButton(UiTextureCache? textures, UiMetrics metrics, string text, bool primary = false) {
        var button = new Button {
            Text = text,
            CustomMinimumSize = new Vector2(0, metrics.Px(ButtonHeightDesign)),
            FocusMode = Control.FocusModeEnum.All,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            Alignment = HorizontalAlignment.Center,
        };
        ApplyButtonSkin(button, textures, metrics, primary);
        return button;
    }

    /// <summary>Applies the barrel-button style boxes and font colours to an existing <see cref="Button"/>.</summary>
    public static void ApplyButtonSkin(Button button, UiTextureCache? textures, UiMetrics metrics, bool primary) {
        // btn.def template00 draws the plate procedurally from white.mat plus frame strips; the banner0
        // lamels are banners, not buttons, so using them as a plate produced navy gradient bars. Recreate
        // the barrel with flat boxes (white plate + dark-brown frame) instead.
        Color plate = primary ? UiPalette.HudBar : UiPalette.MenuButtonNormal;
        Color hoverPlate = primary ? UiPalette.AccentStrong : UiPalette.ButtonHover;
        StyleBox normal = MakeFlatButtonBox(metrics, plate, UiPalette.Menu, 2);
        StyleBox hover = MakeFlatButtonBox(metrics, hoverPlate, UiPalette.Menu, 2);
        StyleBox pressed = MakeFlatButtonBox(metrics, UiPalette.ButtonPressed, UiPalette.Menu, 2);

        var focus = new StyleBoxFlat {
            BgColor = Colors.Transparent,
            DrawCenter = false,
        };
        focus.SetBorderWidthAll(metrics.Px(BorderWidthDesign));
        focus.BorderColor = UiPalette.AccentStrong;
        focus.SetCornerRadiusAll(metrics.Px(PanelRadiusDesign));

        button.AddThemeStyleboxOverride("normal", normal);
        button.AddThemeStyleboxOverride("hover", hover);
        button.AddThemeStyleboxOverride("pressed", pressed);
        button.AddThemeStyleboxOverride("focus", focus);
        button.AddThemeStyleboxOverride("disabled", MakeFlatButtonBox(metrics, UiPalette.ButtonDisabled, UiPalette.TextDisabled, 2));

        button.AddThemeColorOverride("font_color", UiPalette.MenuFont);
        button.AddThemeColorOverride("font_hover_color", UiPalette.MenuFont);
        button.AddThemeColorOverride("font_pressed_color", UiPalette.MenuFont);
        button.AddThemeColorOverride("font_focus_color", UiPalette.MenuFont);
        button.AddThemeColorOverride("font_disabled_color", UiPalette.TextDisabled);
        button.AddThemeFontSizeOverride("font_size", metrics.BodyFontSize);
    }

    /// <summary>Small gold caption label for panel footers/hints (wraps instead of clipping).</summary>
    public static Label MakeCaption(UiMetrics metrics, string text, bool strong = false) {
        var label = new Label {
            Text = text,
            AutowrapMode = TextServer.AutowrapMode.Word,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", metrics.SmallFontSize);
        label.AddThemeColorOverride("font_color", strong ? UiPalette.HudBar : UiPalette.TextOnDark);
        return label;
    }

    /// <summary>
    /// Brand image (original <c>/material/ui/brand_/brand.mat</c>) shown on the menu/intro when the art is
    /// available; returns <c>null</c> when it is not, so callers skip the node instead of showing an empty
    /// rectangle.
    /// </summary>
    public static TextureRect? TryMakeBrand(UiTextureCache? textures, UiMetrics metrics, float heightDesign) {
        Texture2D? texture = textures?.LoadMaterialTexture(BrandMaterial);
        if (texture == null) {
            return null;
        }
        return new TextureRect {
            Texture = texture,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            CustomMinimumSize = new Vector2(0, metrics.Px(heightDesign)),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
    }

    // ---------------------------------------------------------------- internals

    static StyleBox MakePanelBox(UiTextureCache? textures, UiMetrics metrics, Color fill) {
        Texture2D? texture = textures?.LoadMaterialTexture(WhiteMaterial);
        StyleBox box;
        if (texture != null) {
            box = new StyleBoxTexture {
                Texture = texture,
                ModulateColor = fill,
                TextureMarginLeft = 0,
                TextureMarginRight = 0,
                TextureMarginTop = 0,
                TextureMarginBottom = 0,
                AxisStretchHorizontal = StyleBoxTexture.AxisStretchMode.Stretch,
                AxisStretchVertical = StyleBoxTexture.AxisStretchMode.Stretch,
            };
        } else {
            var flat = new StyleBoxFlat {
                BgColor = fill,
            };
            flat.SetBorderWidthAll(metrics.Px(BorderWidthDesign));
            flat.BorderColor = UiPalette.PanelBorder;
            flat.SetCornerRadiusAll(metrics.Px(PanelRadiusDesign));
            box = flat;
        }
        int pad = metrics.Px(PanelPaddingDesign);
        box.ContentMarginLeft = pad;
        box.ContentMarginRight = pad;
        box.ContentMarginTop = pad;
        box.ContentMarginBottom = pad;
        return box;
    }

    /// <summary>
    /// Gold frame: a flat <see cref="UiPalette.HudBar"/> border plus four corner ornaments from the original
    /// <c>corner.mat</c>. <c>c01.mat</c> is a 16x16 corner plate, not a hollow nine-slice — stretching it
    /// over the panel floods the interior with its centre pixels, so it is not used as a frame overlay.
    /// </summary>
    static void AddFrame(Panel panel, UiTextureCache? textures, UiMetrics metrics) {
        var border = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore };
        var box = new StyleBoxFlat {
            BgColor = Colors.Transparent,
            DrawCenter = false,
            BorderColor = UiPalette.HudBar,
        };
        box.SetBorderWidthAll(metrics.Px(BorderWidthDesign));
        box.SetCornerRadiusAll(metrics.Px(PanelRadiusDesign));
        border.AddThemeStyleboxOverride("panel", box);
        border.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        panel.AddChild(border);

        Texture2D? cornerTexture = textures?.LoadMaterialTexture(FrameCornerMaterial);
        if (cornerTexture != null) {
            AddCornerOrnament(panel, cornerTexture, metrics, right: false, bottom: false);
            AddCornerOrnament(panel, cornerTexture, metrics, right: true, bottom: false);
            AddCornerOrnament(panel, cornerTexture, metrics, right: false, bottom: true);
            AddCornerOrnament(panel, cornerTexture, metrics, right: true, bottom: true);
        }
    }

    static void AddCornerOrnament(Panel panel, Texture2D texture, UiMetrics metrics, bool right, bool bottom) {
        int size = metrics.Px(CornerSizeDesign);
        var ornament = new TextureRect {
            Texture = texture,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            FlipH = right,
            FlipV = bottom,
            Modulate = UiPalette.HudBar,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(size, size),
            Size = new Vector2(size, size),
        };
        panel.AddChild(ornament);
        ornament.AnchorLeft = right ? 1f : 0f;
        ornament.AnchorTop = bottom ? 1f : 0f;
        ornament.AnchorRight = ornament.AnchorLeft;
        ornament.AnchorBottom = ornament.AnchorTop;
        ornament.OffsetLeft = right ? -size : -size / 2;
        ornament.OffsetTop = bottom ? -size : -size / 2;
        ornament.OffsetRight = right ? -size / 2 : size / 2;
        ornament.OffsetBottom = bottom ? -size / 2 : size / 2;
    }

    static StyleBoxFlat MakeFlatButtonBox(UiMetrics metrics, Color fill, Color border, int borderWidth) {
        var box = new StyleBoxFlat {
            BgColor = fill,
            BorderColor = border,
            ContentMarginLeft = metrics.Px(24),
            ContentMarginRight = metrics.Px(24),
            ContentMarginTop = metrics.Px(8),
            ContentMarginBottom = metrics.Px(8),
        };
        box.SetBorderWidthAll(metrics.Px(borderWidth));
        box.SetCornerRadiusAll(metrics.Px(PanelRadiusDesign));
        return box;
    }
}
