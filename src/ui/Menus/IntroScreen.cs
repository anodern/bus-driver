using System;
using Godot;

namespace BusDriver.UI.Menus;

/// <summary>
/// Intro splash screen: atmospheric Transit Cockpit dark backdrop + original title artwork (when
/// mounted) + clean bottom "press any key" prompt with subtle fade-in, auto-advancing to the main
/// menu. Never blocks startup when VFS art is absent.
/// </summary>
public partial class IntroScreen : UiScreen {
    /// <summary>Stable screen id used by the router/console registry.</summary>
    public const string ScreenKey = "intro";

    /// <summary>Registers the lazy factory with the shared router.</summary>
    public static void RegisterInto(UiRouter router) {
        ArgumentNullException.ThrowIfNull(router);
        router.Register(ScreenKey, static () => new IntroScreen());
    }

    const string KeyPressAnyKey = "ui_press_any_key";
    const string FallbackPressAnyKey = "Press any key to continue.";

    const string BackgroundMaterial = "/material/ui/intro/background.mat";
    const string TitleBusMaterial = "/material/ui/intro/title_bus.mat";
    const string TitleDriverMaterial = "/material/ui/intro/title_driver.mat";
    const float AutoAdvanceSeconds = 2.6f;

    Label? _promptLabel;
    float _elapsed;
    bool _advanced;

    /// <inheritdoc />
    public override string ScreenName => ScreenKey;

    /// <inheritdoc />
    public override void BuildUi() {
        base.BuildUi();
        Name = "IntroScreen";

        UiChrome.AddBackdrop(this, Textures, BackgroundMaterial, artworkOpacity: 0.42f);

        // Soft bottom vignette so the prompt reads cleanly over any artwork.
        var bottomVignette = new TextureRect {
            Name = "BottomVignette",
            Texture = new GradientTexture2D {
                Gradient = new Gradient {
                    Colors = [Colors.Transparent, UiPalette.WithAlpha(UiPalette.SurfaceBase, 0.88f)],
                    Offsets = [0.45f, 1f],
                },
                Width = 16,
                Height = 256,
                FillFrom = new Vector2(0.5f, 0f),
                FillTo = new Vector2(0.5f, 1f),
            },
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        bottomVignette.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(bottomVignette);

        var center = new CenterContainer { Name = "Center", MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        var column = new VBoxContainer { Name = "Column" };
        column.AddThemeConstantOverride("separation", Metrics.Px(14));
        center.AddChild(column);

        Texture2D? titleBus = Textures?.LoadMaterialTexture(TitleBusMaterial);
        if (titleBus != null) {
            var busTitle = new TextureRect {
                Name = "TitleBus",
                Texture = titleBus,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                CustomMinimumSize = new Vector2(Metrics.Px(460), Metrics.Px(150)),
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
                CustomMinimumSize = new Vector2(Metrics.Px(680), Metrics.Px(148)),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            column.AddChild(driverTitle);
        }

        if (titleBus == null && titleDriver == null) {
            Label title = MakeLabel(UiL10n.Tr("game_name", "Bus Driver"), "HeroNumber", HorizontalAlignment.Center);
            title.Name = "TitleFallback";
            title.AddThemeFontSizeOverride("font_size", Metrics.Px(56));
            title.AddThemeColorOverride("font_color", UiPalette.Accent);
            column.AddChild(title);
        }

        TextureRect? brand = UiChrome.TryMakeBrand(Textures, Metrics, 72f);
        if (brand != null) {
            brand.Name = "Brand";
            brand.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
            column.AddChild(brand);
        }

        // Bottom prompt anchored cleanly near the lower edge.
        var promptHost = new MarginContainer {
            Name = "PromptHost",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        promptHost.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomWide);
        promptHost.OffsetTop = -Metrics.Px(120);
        promptHost.AddThemeConstantOverride("margin_bottom", Metrics.Px(48));
        AddChild(promptHost);

        var promptBox = new VBoxContainer {
            Name = "PromptBox",
            MouseFilter = MouseFilterEnum.Ignore,
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        promptBox.AddThemeConstantOverride("separation", Metrics.Px(10));
        promptHost.AddChild(promptBox);

        var divider = new ColorRect {
            Name = "AccentRule",
            Color = UiPalette.WithAlpha(UiPalette.Accent, 0.55f),
            CustomMinimumSize = new Vector2(Metrics.Px(88), Mathf.Max(2, Metrics.Px(2))),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        promptBox.AddChild(divider);

        _promptLabel = MakeLabel(string.Empty, "MenuSubtitle", HorizontalAlignment.Center);
        _promptLabel.Name = "Prompt";
        _promptLabel.AddThemeFontSizeOverride("font_size", Metrics.BodyFontSize);
        _promptLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        promptBox.AddChild(_promptLabel);

        RefreshTexts();
    }

    /// <inheritdoc />
    public override void OnShow() {
        _elapsed = 0f;
        _advanced = false;
        Modulate = Colors.White;
        UiChrome.AnimateFadeIn(this, 0.30f);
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
    public override void _Input(InputEvent @event) {
        if (!Visible || _advanced) {
            return;
        }
        bool advance = @event switch {
            InputEventKey { Pressed: true, Echo: false } => true,
            InputEventMouseButton { Pressed: true } => true,
            InputEventJoypadButton { Pressed: true } => true,
            _ => false,
        };
        if (advance) {
            GetViewport().SetInputAsHandled();
            Advance();
        }
    }

    void Advance() {
        if (_advanced) {
            return;
        }
        _advanced = true;
        if (Router == null) {
            return;
        }
        if (!Router.ShowByName(MainMenuScreen.ScreenKey)) {
            Router.Back();
        }
    }

    void RefreshTexts() {
        if (_promptLabel != null) {
            _promptLabel.Text = UiL10n.Tr(KeyPressAnyKey, FallbackPressAnyKey);
        }
    }
}
