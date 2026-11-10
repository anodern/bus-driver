using System;
using System.Collections.Generic;
using Godot;

namespace BusDriver.UI.Menus;

/// <summary>
/// M1 main menu (docs/ui-development-plan.md §5 M1): the first real screen of the port, modelled on the
/// information structure of the original <c>base/ui/main_menu.sii</c> — a warm-brown menu panel on the
/// left with the PLAY / OPTIONS / QUIT / ABOUT barrels, a credits side panel on the right and the original
/// frame/brand materials where the VFS provides them.
///
/// <para>All strings go through <see cref="UiL10n.Tr"/> with an English fallback; missing catalog keys are
/// reported to the i18n tooling instead of blocking the build. Play is intentionally inert until the M2
/// mission select lands: it only shows a status line. Esc pops the router stack (no-op on the root screen).
/// </para>
/// </summary>
public partial class MainMenuScreen : UiScreen {
    /// <summary>Stable screen id used by the router/console registry.</summary>
    public const string ScreenKey = "main";

    /// <summary>Registers the lazy factory with the shared router (called by the M1 screen registry).</summary>
    public static void RegisterInto(UiRouter router) {
        ArgumentNullException.ThrowIfNull(router);
        router.Register(ScreenKey, static () => new MainMenuScreen());
    }

    // Localization keys. Missing keys fall back to English and are listed in the M1 report.
    const string KeyGameName = "game_name";
    const string KeyMainMenu = "ui_main_menu";
    const string KeyPlay = "ui_play";
    const string KeyOptions = "ui_options";
    const string KeyQuit = "ui_quit";
    const string KeyAbout = "ui_about";
    const string KeyCredits = "ui_credits";
    const string KeyCreatedBy = "ui_created_by";
    const string KeySoundMusic = "ui_sound_music";
    const string KeyCoverPhoto = "ui_cover_photo";
    const string KeyBack = "ui_back";
    const string KeyPressF1 = "ui_press_f1";
    const string KeyMissionHint = "ui_hint_mission_select_m2";
    const string KeyOptionsHint = "ui_hint_options_unavailable";

    const string FallbackGameName = "Bus Driver";
    const string FallbackMainMenu = "MAIN MENU";
    const string FallbackPlay = "PLAY";
    const string FallbackOptions = "OPTIONS";
    const string FallbackQuit = "QUIT";
    const string FallbackAbout = "ABOUT";
    const string FallbackCredits = "CREDITS";
    const string FallbackCreatedBy = "Created by";
    const string FallbackSoundMusic = "Sound and Music";
    const string FallbackCoverPhoto = "Cover Photo";
    const string FallbackBack = "BACK";
    const string FallbackPressF1 = "PRESS F1 AT ANY TIME TO GET HELP";
    const string FallbackMissionHint = "Mission select arrives in M2.";
    const string FallbackOptionsHint = "Options screen is not available yet.";

    // Original main_menu.sii layout is 1024x768; the chrome is re-shod at the 1920x1080 design baseline.
    const int DesignMargin = 84;
    const int MenuPanelWidth = 620;
    const int CreditsPanelWidth = 520;

    readonly List<(Button Button, string Key, string Fallback)> _actionButtons = new();
    Label? _titleLabel;
    Label? _localeLabel;
    PanelContainer? _menuBanner;
    PanelContainer? _creditsBanner;
    Panel? _menuPanel;
    Panel? _creditsPanel;
    RichTextLabel? _creditsText;
    Label? _statusLabel;
    Label? _footerHint;
    Label? _footerBack;
    Button? _playButton;
    CreditsOverlay? _creditsOverlay;
    string _statusKey = string.Empty;
    string _statusFallback = string.Empty;

    /// <inheritdoc />
    public override string ScreenName => ScreenKey;

    /// <inheritdoc />
    public override void BuildUi() {
        base.BuildUi();
        Name = "MainMenuScreen";

        BuildBackground();

        var margin = new MarginContainer {
            Name = "PageMargin",
            MouseFilter = MouseFilterEnum.Pass,
        };
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        int pad = Metrics.Px(DesignMargin);
        margin.AddThemeConstantOverride("margin_left", pad);
        margin.AddThemeConstantOverride("margin_right", pad);
        margin.AddThemeConstantOverride("margin_top", Metrics.Px(DesignMargin / 2));
        margin.AddThemeConstantOverride("margin_bottom", Metrics.Px(DesignMargin / 2));
        AddChild(margin);

        var page = new VBoxContainer { Name = "Page" };
        page.AddThemeConstantOverride("separation", Metrics.Px(28));
        margin.AddChild(page);

        page.AddChild(BuildHeader());

        var content = new HBoxContainer {
            Name = "Content",
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        content.AddThemeConstantOverride("separation", Metrics.Px(40));
        page.AddChild(content);

        _menuPanel = BuildMenuPanel();
        content.AddChild(_menuPanel);

        content.AddChild(new Control {
            Name = "ContentSpacer",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        });

        _creditsPanel = BuildCreditsPanel();
        content.AddChild(_creditsPanel);

        page.AddChild(BuildFooter());

        _creditsOverlay = new CreditsOverlay { Name = "CreditsOverlay" };
        _creditsOverlay.Initialize(Metrics, Textures);
        AddChild(_creditsOverlay);

        RefreshTexts();
    }

    /// <inheritdoc />
    public override void OnShow() {
        if (_creditsOverlay != null && _creditsOverlay.Visible) {
            _creditsOverlay.Close();
        }
        _playButton?.GrabFocus();
    }

    /// <inheritdoc />
    public override void OnLocaleChanged() {
        RefreshTexts();
        _creditsOverlay?.RefreshTexts();
    }

    /// <inheritdoc />
    public override void OnThemeChanged(Theme theme) {
        // The chrome is rebuilt from the inherited theme; only cached captions need a refresh.
        RefreshTexts();
    }

    /// <inheritdoc />
    public override void _UnhandledKeyInput(InputEvent @event) {
        if (@event is not InputEventKey key || !key.Pressed || key.Echo) {
            return;
        }
        if (key.Keycode != Key.Escape) {
            return;
        }
        if (_creditsOverlay != null && _creditsOverlay.Visible) {
            _creditsOverlay.Close();
            GetViewport().SetInputAsHandled();
            return;
        }
        if (Router != null && Router.Back()) {
            GetViewport().SetInputAsHandled();
        }
    }

    // ---------------------------------------------------------------- layout

    void BuildBackground() {
        var backdrop = new ColorRect {
            Name = "Backdrop",
            Color = UiPalette.Backdrop,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(backdrop);

        // A soft vertical warm gradient keeps the flat colour from looking like a solid placeholder.
        var gradient = new Gradient {
            Colors = [UiPalette.Backdrop, UiPalette.FromArgb(0xFF4A3626), UiPalette.FromArgb(0xFF2A1F18)],
            Offsets = [0f, 0.55f, 1f],
        };
        var gradientTexture = new GradientTexture2D {
            Gradient = gradient,
            Width = 16,
            Height = 256,
            FillFrom = new Vector2(0.5f, 0f),
            FillTo = new Vector2(0.5f, 1f),
        };
        var backgroundImage = new TextureRect {
            Name = "Gradient",
            Texture = gradientTexture,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        backgroundImage.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(backgroundImage);
    }

    Control BuildHeader() {
        var header = new HBoxContainer { Name = "Header" };
        header.AddThemeConstantOverride("separation", Metrics.Px(20));

        _titleLabel = MakeLabel(UiL10n.Tr(KeyGameName, FallbackGameName), "MenuTitle", HorizontalAlignment.Left);
        _titleLabel.Name = "GameTitle";
        // The game name is a short brand token; never let it wrap into two lines ("Bus" / "Driver").
        _titleLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _titleLabel.AddThemeFontSizeOverride("font_size", Metrics.HeadingFontSize);
        _titleLabel.AddThemeColorOverride("font_color", UiPalette.HudBar);
        _titleLabel.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        header.AddChild(_titleLabel);

        header.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        _localeLabel = MakeLabel(LocaleDisplay(), "SmallLabel", HorizontalAlignment.Right);
        _localeLabel.Name = "LocaleChip";
        _localeLabel.AddThemeColorOverride("font_color", UiPalette.HudBar);
        _localeLabel.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        _localeLabel.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
        // A locale tag is a single token ("ZH-CN"): wrapping at hyphens used to stack it vertically in
        // narrow layouts, so keep it on one line and reserve its full width.
        _localeLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _localeLabel.CustomMinimumSize = new Vector2(Metrics.Px(96), 0);
        header.AddChild(_localeLabel);
        return header;
    }

    Panel BuildMenuPanel() {
        Panel panel = UiChrome.MakePanel(Textures, Metrics);
        panel.Name = "MenuPanel";
        panel.CustomMinimumSize = new Vector2(Metrics.Px(MenuPanelWidth), 0);
        panel.SizeFlagsVertical = SizeFlags.ExpandFill;

        VBoxContainer body = UiChrome.MakePanelBody(Metrics, 34, 16);
        body.Name = "MenuContent";
        panel.AddChild(body);

        _menuBanner = UiChrome.MakeBanner(Metrics, UiL10n.Tr(KeyMainMenu, FallbackMainMenu),
            HorizontalAlignment.Left);
        _menuBanner.Name = "MenuBanner";
        body.AddChild(_menuBanner);

        var buttons = new VBoxContainer { Name = "Actions" };
        buttons.AddThemeConstantOverride("separation", Metrics.Px(14));
        body.AddChild(buttons);

        _playButton = AddActionButton(buttons, KeyPlay, FallbackPlay, StartMissionSelect);
        AddActionButton(buttons, KeyOptions, FallbackOptions, OpenOptions);
        AddActionButton(buttons, KeyQuit, FallbackQuit, QuitGame);
        AddActionButton(buttons, KeyAbout, FallbackAbout, OpenCredits);

        body.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        _statusLabel = UiChrome.MakeCaption(Metrics, string.Empty);
        _statusLabel.Name = "Status";
        _statusLabel.CustomMinimumSize = new Vector2(0, Metrics.Px(52));
        _statusLabel.AutowrapMode = TextServer.AutowrapMode.Word;
        body.AddChild(_statusLabel);
        return panel;
    }

    Panel BuildCreditsPanel() {
        Panel panel = UiChrome.MakePanel(Textures, Metrics, UiChromeFlavor.Menu);
        panel.Name = "CreditsPanel";
        panel.CustomMinimumSize = new Vector2(Metrics.Px(CreditsPanelWidth), 0);
        panel.SizeFlagsVertical = SizeFlags.ExpandFill;
        panel.MouseFilter = MouseFilterEnum.Pass;

        VBoxContainer body = UiChrome.MakePanelBody(Metrics, 30, 14);
        body.Name = "CreditsContent";
        panel.AddChild(body);

        _creditsBanner = UiChrome.MakeBanner(Metrics, UiL10n.Tr(KeyCredits, FallbackCredits),
            HorizontalAlignment.Left);
        PanelContainer banner = _creditsBanner;
        banner.Name = "CreditsBanner";
        body.AddChild(banner);

        _creditsText = new RichTextLabel {
            Name = "CreditsText",
            BbcodeEnabled = false,
            FitContent = false,
            ScrollActive = false,
            SelectionEnabled = false,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _creditsText.AddThemeFontSizeOverride("normal_font_size", Metrics.SmallFontSize);
        _creditsText.AddThemeColorOverride("default_color", UiPalette.TextOnDark);
        body.AddChild(_creditsText);

        Label link = UiChrome.MakeCaption(Metrics, "www.busmu.cn", strong: true);
        link.Name = "Link";
        body.AddChild(link);
        return panel;
    }

    Control BuildFooter() {
        var footer = new HBoxContainer { Name = "Footer" };
        footer.AddThemeConstantOverride("separation", Metrics.Px(16));

        _footerHint = UiChrome.MakeCaption(Metrics, string.Empty);
        _footerHint.Name = "HelpHint";
        _footerHint.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        footer.AddChild(_footerHint);

        _footerBack = UiChrome.MakeCaption(Metrics, string.Empty);
        _footerBack.Name = "BackHint";
        _footerBack.HorizontalAlignment = HorizontalAlignment.Right;
        _footerBack.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
        _footerBack.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        // The original hint is a single line ("ESC  BACK"). Word autowrap cannot break CJK text at
        // spaces, so it degenerated into one glyph per line; keep the hint on one line instead.
        _footerBack.AutowrapMode = TextServer.AutowrapMode.Off;
        footer.AddChild(_footerBack);
        return footer;
    }

    Button AddActionButton(Container parent, string key, string fallback, Action onPressed) {
        Button button = UiChrome.MakeButton(Textures, Metrics, UiL10n.Tr(key, fallback));
        button.Name = "Action" + parent.GetChildCount();
        button.Pressed += onPressed;
        parent.AddChild(button);
        _actionButtons.Add((button, key, fallback));
        return button;
    }

    // ---------------------------------------------------------------- behaviour

    void StartMissionSelect() {
        // M2 wiring: the route/mission list is its own routed screen (UiScreenRegistry).
        if (Router != null && Router.ShowByName("mission_select")) {
            if (_statusLabel != null) {
                _statusLabel.Text = string.Empty;
                _statusKey = string.Empty;
            }
            return;
        }
        // M2 screen not registered yet (e.g. a preview harness): keep the hint instead of failing.
        SetStatus(KeyMissionHint, FallbackMissionHint);
    }

    void OpenOptions() {
        if (Router != null && Router.ShowByName("options")) {
            if (_statusLabel != null) {
                _statusLabel.Text = string.Empty;
                _statusKey = string.Empty;
            }
            return;
        }
        SetStatus(KeyOptionsHint, FallbackOptionsHint);
    }

    void QuitGame() {
        GetTree().Quit();
    }

    void OpenCredits() {
        _creditsOverlay?.Open();
    }

    /// <summary>Dev-preview hook: opens the About/Credits overlay without simulating a click.</summary>
    internal void ShowCreditsForPreview() => OpenCredits();

    void SetStatus(string key, string fallback) {
        _statusKey = key;
        _statusFallback = fallback;
        if (_statusLabel != null) {
            _statusLabel.Text = UiL10n.Tr(key, fallback);
        }
    }

    void RefreshTexts() {
        if (_titleLabel != null) {
            _titleLabel.Text = UiL10n.Tr(KeyGameName, FallbackGameName);
        }
        if (_localeLabel != null) {
            _localeLabel.Text = LocaleDisplay();
        }
        if (_menuBanner != null && _menuBanner.GetChildCount() > 0 && _menuBanner.GetChild(0) is Label menuTitle) {
            menuTitle.Text = UiL10n.Tr(KeyMainMenu, FallbackMainMenu);
        }
        if (_creditsBanner != null && _creditsBanner.GetChildCount() > 0 &&
            _creditsBanner.GetChild(0) is Label creditsTitle) {
            creditsTitle.Text = UiL10n.Tr(KeyCredits, FallbackCredits);
        }
        foreach ((Button button, string key, string fallback) in _actionButtons) {
            if (IsInstanceValid(button)) {
                button.Text = UiL10n.Tr(key, fallback);
            }
        }
        if (_statusLabel != null) {
            _statusLabel.Text = string.IsNullOrEmpty(_statusKey)
                ? string.Empty
                : UiL10n.Tr(_statusKey, _statusFallback);
        }
        if (_creditsText != null) {
            _creditsText.Text = BuildCreditsText(shortForm: true);
        }
        if (_footerHint != null) {
            _footerHint.Text = UiL10n.Tr(KeyPressF1, FallbackPressF1);
        }
        if (_footerBack != null) {
            _footerBack.Text = "ESC  " + UiL10n.Tr(KeyBack, FallbackBack);
        }
    }

    static string BuildCreditsText(bool shortForm) {
        var lines = new List<string> { "Bus Driver (2007)" };
        lines.Add(UiL10n.Tr(KeyCreatedBy, FallbackCreatedBy) + ": SCS Software");
        lines.Add(string.Empty);
        lines.Add(UiL10n.Tr(KeySoundMusic, FallbackSoundMusic));
        lines.Add(UiL10n.Tr(KeyCoverPhoto, FallbackCoverPhoto));
        if (!shortForm) {
            lines.Add(string.Empty);
            lines.Add("www.busmu.cn");
            lines.Add(string.Empty);
            lines.Add("Godot 4.8 / C# fan port");
        }
        return string.Join('\n', lines);
    }

    static string LocaleDisplay() {
        string locale = UiL10n.Locale;
        return string.IsNullOrEmpty(locale) ? "EN" : locale.Replace('_', '-').ToUpperInvariant();
    }

    /// <summary>Text used by the About overlay (kept public-static so the overlay stays a dumb view).</summary>
    internal static string CreditsBody() => BuildCreditsText(shortForm: false);
}
