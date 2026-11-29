using Godot;

namespace BusDriver.UI.Menus;

/// <summary>
/// Modal "About / Credits" card opened from the main menu. Built lazily on first <see cref="Open"/>
/// using the unified Transit Cockpit dark dialog chrome.
/// </summary>
public partial class CreditsOverlay : Control {
    UiMetrics _metrics = new();
    UiTextureCache? _textures;
    bool _built;
    Label? _titleLabel;
    RichTextLabel? _text;
    Button? _closeButton;

    /// <summary>Raised after the overlay was closed.</summary>
    public event System.Action? Closed;

    /// <summary>True while the overlay is visible.</summary>
    public bool IsOpen => Visible;

    /// <summary>Injects the shared metrics/skin cache.</summary>
    public void Initialize(UiMetrics metrics, UiTextureCache? textures) {
        _metrics = metrics ?? new UiMetrics();
        _textures = textures;
    }

    /// <summary>Shows the overlay, building the widget tree on first use.</summary>
    public void Open() {
        EnsureBuilt();
        Visible = true;
        RefreshTexts();
        UiChrome.AnimateFadeIn(this, 0.14f);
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

    /// <summary>Re-localises the cached credits text.</summary>
    public void RefreshTexts() {
        if (_titleLabel != null) {
            _titleLabel.Text = UiL10n.Tr("ui_credits", "CREDITS");
        }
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
        panel.CustomMinimumSize = new Vector2(_metrics.Px(620), _metrics.Px(440));
        center.AddChild(panel);

        VBoxContainer body = UiChrome.MakePanelBody(_metrics, 28, 16);
        panel.AddChild(body);

        PanelContainer banner = UiChrome.MakeBanner(_metrics, UiL10n.Tr("ui_credits", "CREDITS"),
            HorizontalAlignment.Left, primary: true);
        banner.Name = "Banner";
        _titleLabel = banner.GetChildCount() > 0 ? banner.GetChild<Label>(0) : null;
        body.AddChild(banner);

        PanelContainer card = UiChrome.MakeCard(_metrics, 20, 16, inset: true);
        card.SizeFlagsVertical = SizeFlags.ExpandFill;
        body.AddChild(card);

        _text = new RichTextLabel {
            Name = "CreditsText",
            BbcodeEnabled = false,
            FitContent = false,
            ScrollActive = true,
            SelectionEnabled = false,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _text.AddThemeFontSizeOverride("normal_font_size", _metrics.BodyFontSize);
        _text.AddThemeColorOverride("default_color", UiPalette.TextPrimary);
        card.AddChild(_text);

        var footerRow = new HBoxContainer { Name = "FooterRow" };
        footerRow.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        _closeButton = UiChrome.MakeButton(_textures, _metrics, UiL10n.Tr("ui_back", "BACK"), primary: false);
        _closeButton.Name = "CloseButton";
        _closeButton.CustomMinimumSize = new Vector2(_metrics.Px(160), _metrics.Px(46));
        _closeButton.Pressed += Close;
        footerRow.AddChild(_closeButton);
        body.AddChild(footerRow);
    }
}
