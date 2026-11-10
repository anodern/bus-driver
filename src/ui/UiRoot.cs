using System;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Root of the port's menu/HUD UI (docs/ui-development-plan.md §5 M0). One full-rect
/// <see cref="Control"/> that owns the responsive metrics, the local <see cref="Theme"/>, the
/// <see cref="UiRouter"/> screen stack and the <see cref="UiTextureCache"/>.
///
/// <para><b>Scoping.</b> The theme is assigned to this node only, so it is inherited by the UI tree
/// while the debug console, editor and vehicle dashboard keep their own look. Nothing here writes
/// <c>gui/theme/custom</c> or any other ProjectSettings entry.</para>
///
/// <para>The node is scene-agnostic: it can be dropped into the menu scene, a dev scene or
/// instantiated from the smoke test. The main scene is switched by the Lead once the menu work
/// starts, so this class never touches <c>project.godot</c>.</para>
/// </summary>
public partial class UiRoot : Control {
    /// <summary>Most recently created root (null once freed); handy for debug commands/tests.</summary>
    public static UiRoot? Instance { get; private set; }

    readonly UiMetrics _metrics = new();

    ColorRect? _backdrop;
    Control? _screenLayer;
    UiRouter? _router;
    Theme? _activeTheme;
    bool _readyDone;
    bool _consoleCommandRequested;
    bool _l10nListenerAdded;
    bool _l10nListenerAttempted;

    /// <summary>Responsive metrics (design 1920×1080, scale clamp 0.75 … 2.0).</summary>
    public UiMetrics Metrics => _metrics;

    /// <summary>Screen stack; <c>null</c> until <c>_Ready</c> finished.</summary>
    public UiRouter? Router => _router;

    /// <summary>DDS/skin cache shared by screens.</summary>
    public UiTextureCache Textures { get; } = new();

    /// <summary>The theme currently assigned to this node (rebuilt when the viewport scale changes).</summary>
    public Theme? ActiveTheme => _activeTheme;

    /// <summary>Container the router mounts screens into.</summary>
    public Control? ScreenLayer => _screenLayer;

    /// <summary>Raised whenever the theme was rebuilt (font scale or fallback change).</summary>
    public event Action<Theme>? ThemeRebuilt;

    /// <summary>True when <c>_Ready</c> finished wiring the layers/router.</summary>
    public bool IsReady => _readyDone;

    /// <summary>Screen shown at startup; defaults to <see cref="PlaceholderScreen"/> (M0).</summary>
    public Func<UiScreen> InitialScreenFactory { get; set; } = static () => new PlaceholderScreen();

    public override void _Ready() {
        Instance = this;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        // The UI text is translated explicitly through UiL10n; node auto-translation is off
        // (§6: every string is looked up by key so the catalogs stay the single source of truth).
        AutoTranslateMode = AutoTranslateModeEnum.Disabled;
        MouseFilter = MouseFilterEnum.Stop;
        ProcessMode = ProcessModeEnum.Always;

        BuildLayers();

        // Viewport size is often (0, 0) during _Ready; Metrics.Update clamps to the design baseline
        // and the deferred refresh picks up the real size as soon as the window is sized.
        _metrics.Update(GetViewportRect().Size);
        RebuildTheme();

        _router = new UiRouter { Name = "UiRouter", ProcessMode = ProcessModeEnum.Always };
        AddChild(_router);
        _router.Initialize(_screenLayer!, _metrics, Textures);

        _metrics.Changed += OnMetricsChanged;
        GetViewport().SizeChanged += OnViewportSizeChanged;

        _router.Show(InitialScreenFactory());
        _readyDone = true;

        CallDeferred(nameof(DeferredStartup));
    }

    void DeferredStartup() {
        if (!IsInsideTree()) {
            return;
        }
        _metrics.Update(GetViewportRect().Size);
        RebuildTheme();
        TryRegisterConsoleCommand();
        TryAddLocaleListener();
    }

    public override void _ExitTree() {
        _metrics.Changed -= OnMetricsChanged;
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null && IsInstanceValid(viewport)) {
                viewport.SizeChanged -= OnViewportSizeChanged;
            }
        } catch (ObjectDisposedException) {
            // The viewport is already gone; nothing to unregister.
        }
        if (_l10nListenerAdded) {
            UiL10n.RemoveListener(OnLocaleChanged);
            _l10nListenerAdded = false;
        }
        if (Instance == this) {
            Instance = null;
        }
    }

    public override void _Process(double delta) {
        // One-shot deferred work that can only succeed once the autoloads/fonts exist.
        if (!_consoleCommandRequested) {
            TryRegisterConsoleCommand();
        }
        if (!_l10nListenerAdded && !_l10nListenerAttempted) {
            TryAddLocaleListener();
        }
    }

    // ---------------------------------------------------------------- layers

    void BuildLayers() {
        _backdrop = new ColorRect {
            Name = "Backdrop",
            Color = UiPalette.Backdrop,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_backdrop);

        _screenLayer = new Control {
            Name = "ScreenLayer",
            MouseFilter = MouseFilterEnum.Pass,
        };
        _screenLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_screenLayer);
    }

    // ---------------------------------------------------------------- metrics / theme

    void OnViewportSizeChanged() {
        if (IsInstanceValid(GetViewport())) {
            _metrics.Update(GetViewport().GetVisibleRect().Size);
        }
    }

    void OnMetricsChanged() {
        RebuildTheme();
    }

    /// <summary>Rebuilds the local theme from the current metrics and pushes it to live screens.</summary>
    public void RebuildTheme() {
        Theme theme = UiThemeFactory.Build(_metrics);
        _activeTheme = theme;
        Theme = theme;
        _router?.NotifyThemeChanged(theme);
        ThemeRebuilt?.Invoke(theme);
    }

    // ---------------------------------------------------------------- console / locale hooks

    void TryRegisterConsoleCommand() {
        if (_consoleCommandRequested || _router == null) {
            return;
        }
        try {
            _router.TryRegisterConsoleCommands();
            if (DebugConsole.Instance != null) {
                _consoleCommandRequested = true;
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiRoot could not register the console command: {e.Message}");
            _consoleCommandRequested = true;
        }
    }

    void TryAddLocaleListener() {
        _l10nListenerAttempted = true;
        if (!UiL10n.Ready) {
            // Try again on the next frame while the autoload is still initializing.
            _l10nListenerAttempted = false;
            return;
        }
        try {
            UiL10n.AddListener(OnLocaleChanged);
            _l10nListenerAdded = true;
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiRoot could not subscribe to LocaleChanged: {e.Message}");
        }
    }

    void OnLocaleChanged() {
        _router?.NotifyLocaleChanged();
    }
}
