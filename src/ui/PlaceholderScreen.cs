using Godot;

namespace BusDriver.UI;

/// <summary>
/// M0 placeholder menu screen (docs/ui-development-plan.md §5 M0): proves that <see cref="UiRoot"/>,
/// the local theme, the router and the localization façade are wired together before the real main
/// menu exists. The Back button is deliberately inert — the real menu navigation arrives in M1.
/// </summary>
public partial class PlaceholderScreen : UiScreen {
    public const string TitleKey = "ui_main_menu_placeholder";
    public const string BodyKey = "ui_placeholder_body";
    public const string BackKey = "ui_back";

    Label? _title;
    Label? _subtitle;
    Label? _body;
    Label? _fontStatus;
    Label? _footer;
    Button? _backButton;

    /// <inheritdoc />
    public override string ScreenName => "placeholder";

    /// <inheritdoc />
    public override void BuildUi() {
        base.BuildUi();
        Name = "PlaceholderScreen";

        var center = new CenterContainer {
            Name = "Center",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        var panel = new PanelContainer {
            Name = "Panel",
            CustomMinimumSize = new Vector2(Metrics.Px(900f), 0f),
        };
        center.AddChild(panel);

        var vbox = new VBoxContainer {
            Name = "Content",
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        vbox.AddThemeConstantOverride("separation", Metrics.Px(18f));
        panel.AddChild(vbox);

        _title = MakeLabel(UiL10n.Tr(TitleKey, "Main Menu (placeholder)"), "MenuTitle",
            HorizontalAlignment.Center);
        _title.Name = "Title";
        vbox.AddChild(_title);

        _subtitle = MakeLabel(UiL10n.Tr("ui_placeholder_subtitle", "M0 UI skeleton"), "MenuSubtitle",
            HorizontalAlignment.Center);
        _subtitle.Name = "Subtitle";
        vbox.AddChild(_subtitle);

        var separator = new HSeparator { Name = "Separator" };
        vbox.AddChild(separator);

        _body = MakeLabel(
            UiL10n.Tr(BodyKey,
                "UiRoot, UiRouter and the local theme are running. Menu screens are built in code " +
                "with Godot Controls and translated through the L10n catalog."),
            null, HorizontalAlignment.Center);
        _body.Name = "Body";
        vbox.AddChild(_body);

        _backButton = new Button {
            Name = "BackButton",
            Text = UiL10n.Tr(BackKey, "Back"),
            CustomMinimumSize = new Vector2(Metrics.Px(240f), Metrics.Px(60f)),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            FocusMode = FocusModeEnum.All,
        };
        // M0: intentionally no Pressed handler; the real navigation is added in M1.
        _backButton.SetMeta("ui_inert", true);
        vbox.AddChild(_backButton);

        _fontStatus = MakeLabel(string.Empty, "SmallLabel", HorizontalAlignment.Center);
        _fontStatus.Name = "FontStatus";
        vbox.AddChild(_fontStatus);

        _footer = MakeLabel(string.Empty, "SmallLabel", HorizontalAlignment.Center);
        _footer.Name = "Footer";
        vbox.AddChild(_footer);

        RefreshTexts();
        RefreshDiagnostics();
    }

    /// <inheritdoc />
    public override void OnShow() {
        RefreshTexts();
        RefreshDiagnostics();
    }

    /// <inheritdoc />
    public override void OnThemeChanged(Theme theme) {
        RefreshDiagnostics();
    }

    /// <inheritdoc />
    public override void OnLocaleChanged() {
        RefreshTexts();
        RefreshDiagnostics();
    }

    void RefreshTexts() {
        if (_title != null) {
            _title.Text = UiL10n.Tr(TitleKey, "Main Menu (placeholder)");
        }
        if (_subtitle != null) {
            _subtitle.Text = UiL10n.Tr("ui_placeholder_subtitle", "M0 UI skeleton");
        }
        if (_body != null) {
            _body.Text = UiL10n.Tr(BodyKey,
                "UiRoot, UiRouter and the local theme are running. Menu screens are built in code " +
                "with Godot Controls and translated through the L10n catalog.");
        }
        if (_backButton != null) {
            _backButton.Text = UiL10n.Tr(BackKey, "Back");
        }
    }

    /// <summary>Shows the live font/scale/locale state — useful in smoke-test screenshots.</summary>
    void RefreshDiagnostics() {
        if (_fontStatus != null) {
            string latin = UiThemeFactory.LastBuildLatinFontLoaded ? "NotoSans-Regular.ttf" : "system fallback";
            string cjk = UiThemeFactory.LastBuildCjkFontLoaded ? "NotoSansSC-Regular.otf" : "system fallback";
            _fontStatus.Text = $"font: {latin}  cjk: {cjk}";
        }
        if (_footer != null) {
            string locale = UiL10n.Ready ? UiL10n.Locale : "n/a";
            _footer.Text = $"screen={ScreenName}  scale={Metrics.Scale:0.00}  " +
                           $"viewport={Metrics.ViewportSize.X:0}×{Metrics.ViewportSize.Y:0}  locale={locale}";
        }
    }
}
