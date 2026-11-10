using System;
using Godot;

namespace BusDriver.UI.Menus;

/// <summary>
/// M1 intro splash (docs/ui-development-plan.md §5 M1): the original intro artwork plus the "press any key"
/// prompt, auto-advancing to the main menu after a couple of seconds. It never blocks startup — the screen
/// registry decides whether the intro is shown before <see cref="MainMenuScreen"/> — and every visual asset
/// goes through <see cref="UiTextureCache.LoadMaterialTexture"/> so a missing VFS simply skips that layer.
/// </summary>
public partial class IntroScreen : UiScreen {
    /// <summary>Stable screen id used by the router/console registry.</summary>
    public const string ScreenKey = "intro";

    /// <summary>Registers the lazy factory with the shared router (called by the M1 screen registry).</summary>
    public static void RegisterInto(UiRouter router) {
        ArgumentNullException.ThrowIfNull(router);
        router.Register(ScreenKey, static () => new IntroScreen());
    }

    const string KeyPressAnyKey = "ui_press_any_key";
    const string FallbackPressAnyKey = "Press any key to continue.";
    const string KeyBack = "ui_back";
    const string FallbackBack = "BACK";

    const string BackgroundMaterial = "/material/ui/intro/background.mat";
    const string TitleBusMaterial = "/material/ui/intro/title_bus.mat";
    const string TitleDriverMaterial = "/material/ui/intro/title_driver.mat";
    const float AutoAdvanceSeconds = 2.6f;

    Label? _promptLabel;
    Label? _skipHint;
    float _elapsed;
    bool _advanced;

    /// <inheritdoc />
    public override string ScreenName => ScreenKey;

    /// <inheritdoc />
    public override void BuildUi() {
        base.BuildUi();
        Name = "IntroScreen";

        var backdrop = new ColorRect {
            Name = "Backdrop",
            Color = UiPalette.Backdrop,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(backdrop);

        Texture2D? background = Textures?.LoadMaterialTexture(BackgroundMaterial);
        if (background != null) {
            var backgroundImage = new TextureRect {
                Name = "Background",
                Texture = background,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            backgroundImage.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            AddChild(backgroundImage);
        }

        // Keep the prompt legible over any artwork.
        var scrim = new ColorRect {
            Name = "Scrim",
            Color = UiPalette.WithAlpha(Colors.Black, 0.22f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(scrim);

        var center = new CenterContainer { Name = "Center", MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        var column = new VBoxContainer { Name = "Column" };
        column.AddThemeConstantOverride("separation", Metrics.Px(18));
        center.AddChild(column);

        Texture2D? titleBus = Textures?.LoadMaterialTexture(TitleBusMaterial);
        if (titleBus != null) {
            var busTitle = new TextureRect {
                Name = "TitleBus",
                Texture = titleBus,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                CustomMinimumSize = new Vector2(Metrics.Px(520), Metrics.Px(180)),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            column.AddChild(busTitle);
        }

        Texture2D? titleDriver = Textures?.LoadMaterialTexture(TitleDriverMaterial);
        if (titleDriver != null) {
            var driverTitle = new TextureRect {
                Name = "TitleDriver",
                Texture = titleDriver,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                CustomMinimumSize = new Vector2(Metrics.Px(760), Metrics.Px(170)),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            column.AddChild(driverTitle);
        }

        if (titleBus == null && titleDriver == null) {
            Label title = MakeLabel(UiL10n.Tr("game_name", "Bus Driver"), "MenuTitle", HorizontalAlignment.Center);
            title.Name = "TitleFallback";
            title.AddThemeFontSizeOverride("font_size", Metrics.HeadingFontSize);
            title.AddThemeColorOverride("font_color", UiPalette.HudBar);
            column.AddChild(title);
        }

        TextureRect? brand = UiChrome.TryMakeBrand(Textures, Metrics, 96f);
        if (brand != null) {
            brand.Name = "Brand";
            brand.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
            column.AddChild(brand);
        }

        column.AddChild(new Control {
            Name = "PromptSpacer",
            CustomMinimumSize = new Vector2(0, Metrics.Px(80)),
            MouseFilter = MouseFilterEnum.Ignore,
        });

        _promptLabel = MakeLabel(string.Empty, "MenuSubtitle", HorizontalAlignment.Center);
        _promptLabel.Name = "Prompt";
        _promptLabel.AddThemeColorOverride("font_color", UiPalette.TextOnDark);
        column.AddChild(_promptLabel);

        _skipHint = UiChrome.MakeCaption(Metrics, string.Empty);
        _skipHint.Name = "SkipHint";
        _skipHint.HorizontalAlignment = HorizontalAlignment.Center;
        column.AddChild(_skipHint);

        RefreshTexts();
    }

    /// <inheritdoc />
    public override void OnShow() {
        _elapsed = 0f;
        _advanced = false;
        Modulate = Colors.White;
        // Fade in from black so the splash does not pop when the scene switches.
        Tween tween = CreateTween();
        tween.TweenProperty(this, "modulate:a", 1f, 0.35f).From(0f);
        RefreshTexts();
    }

    /// <inheritdoc />
    public override void OnLocaleChanged() => RefreshTexts();

    /// <inheritdoc />
    public override void _Process(double delta) {
        if (!Visible || _advanced) {
            return;
        }
        _elapsed += (float)delta;
        if (_elapsed >= AutoAdvanceSeconds) {
            Advance();
        }
    }

    /// <inheritdoc />
    public override void _UnhandledInput(InputEvent @event) {
        if (!Visible || _advanced) {
            return;
        }
        bool advance = @event switch {
            InputEventKey key => key.Pressed && !key.Echo,
            InputEventMouseButton mouse => mouse.Pressed,
            InputEventJoypadButton joypad => joypad.Pressed,
            _ => false,
        };
        if (!advance) {
            return;
        }
        GetViewport().SetInputAsHandled();
        Advance();
    }

    /// <summary>Leaves the splash for the main menu (registered factory first, direct screen as fallback).</summary>
    void Advance() {
        if (_advanced) {
            return;
        }
        _advanced = true;
        if (Router == null) {
            Hide();
            return;
        }
        if (Router.ShowByName(MainMenuScreen.ScreenKey)) {
            return;
        }
        // The registry normally registers "main"; standalone previews fall back to a fresh menu screen.
        Router.Show(new MainMenuScreen());
    }

    void RefreshTexts() {
        if (_promptLabel != null) {
            _promptLabel.Text = UiL10n.Tr(KeyPressAnyKey, FallbackPressAnyKey);
        }
        if (_skipHint != null) {
            _skipHint.Text = "ESC / " + UiL10n.Tr(KeyBack, FallbackBack);
        }
    }
}
