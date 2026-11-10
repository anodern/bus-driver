using Godot;

namespace BusDriver.UI.Menus;

/// <summary>
/// Modal "About / Credits" panel of the M1 main menu (the original menu carried the credits block next to
/// the buttons; the port shows it as an overlay so it can be dismissed with Esc/Back). Built lazily on first
/// <see cref="Open"/> from the shared <see cref="UiTextureCache"/> chrome, with the same flat fallback as the
/// rest of the menus when the original art is unavailable.
/// </summary>
public partial class CreditsOverlay : Control {
    UiMetrics _metrics = new();
    UiTextureCache? _textures;
    bool _built;
    RichTextLabel? _text;
    Button? _closeButton;

    /// <summary>Raised after the overlay was closed (kept for callers that want to restore focus).</summary>
    public event System.Action? Closed;

    /// <summary>True while the overlay is visible.</summary>
    public bool IsOpen => Visible;

    /// <summary>Injects the shared metrics/skin cache; safe to call before the node is in the tree.</summary>
    public void Initialize(UiMetrics metrics, UiTextureCache? textures) {
        _metrics = metrics ?? new UiMetrics();
        _textures = textures;
    }

    /// <summary>Shows the overlay, building the widget tree on first use.</summary>
    public void Open() {
        EnsureBuilt();
        Visible = true;
        RefreshTexts();
        _closeButton?.GrabFocus();
    }

    /// <summary>Hides the overlay and notifies listeners.</summary>
    public void Close() {
        if (!Visible) {
            return;
        }
        Visible = false;
        Closed?.Invoke();
    }

    /// <summary>Re-localises the cached credits text (called by the menu on locale changes).</summary>
    public void RefreshTexts() {
        if (_text != null) {
            _text.Text = MainMenuScreen.CreditsBody();
        }
        if (_closeButton != null) {
            _closeButton.Text = UiL10n.Tr("ui_back", "BACK");
        }
    }

    // ---------------------------------------------------------------- build

    void EnsureBuilt() {
        if (_built) {
            return;
        }
        _built = true;
        Visible = false;
        MouseFilter = MouseFilterEnum.Stop;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // Full-screen scrim: clicking outside the panel closes the overlay.
        var scrim = new Button {
            Name = "Scrim",
            Flat = true,
            FocusMode = FocusModeEnum.None,
            MouseFilter = MouseFilterEnum.Stop,
        };
        var scrimStyle = new StyleBoxFlat { BgColor = UiPalette.Scrim };
        scrim.AddThemeStyleboxOverride("normal", scrimStyle);
        scrim.AddThemeStyleboxOverride("hover", scrimStyle);
        scrim.AddThemeStyleboxOverride("pressed", scrimStyle);
        scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        scrim.Pressed += Close;
        AddChild(scrim);

        var center = new CenterContainer { Name = "Center", MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        Panel panel = UiChrome.MakePanel(_textures, _metrics, UiChromeFlavor.Dialog);
        panel.Name = "CreditsPanel";
        panel.CustomMinimumSize = new Vector2(_metrics.Px(780), _metrics.Px(560));
        center.AddChild(panel);

        VBoxContainer body = UiChrome.MakePanelBody(_metrics, 36, 18);
        panel.AddChild(body);

        PanelContainer banner = UiChrome.MakeBanner(_metrics, UiL10n.Tr("ui_credits", "CREDITS"),
            HorizontalAlignment.Center);
        banner.Name = "Banner";
        body.AddChild(banner);

        _text = new RichTextLabel {
            Name = "CreditsText",
            BbcodeEnabled = false,
            FitContent = false,
            ScrollActive = false,
            SelectionEnabled = false,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _text.AddThemeFontSizeOverride("normal_font_size", _metrics.BodyFontSize);
        _text.AddThemeColorOverride("default_color", UiPalette.TextOnDark);
        body.AddChild(_text);

        _closeButton = UiChrome.MakeButton(_textures, _metrics, UiL10n.Tr("ui_back", "BACK"));
        _closeButton.Name = "CloseButton";
        _closeButton.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
        _closeButton.CustomMinimumSize = new Vector2(_metrics.Px(260), _metrics.Px(64));
        _closeButton.Pressed += Close;
        body.AddChild(_closeButton);
    }
}
