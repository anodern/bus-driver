using System;
using BusDriver.Game;
using Godot;

namespace BusDriver.UI.Loading;

/// <summary>Visual state of the loading screen (docs/ui-development-plan.md §5 M2).</summary>
public enum LoadingViewState {
    /// <summary>A launch is in progress (the progress bar is showing).</summary>
    Loading,
    /// <summary>The launch finished; the view shows 100% and waits to be hidden.</summary>
    Ready,
    /// <summary>The launch failed; the view shows the runtime message and a retry action.</summary>
    Failed,
}

/// <summary>
/// Builder for the M2 loading page: a centered warm-brown panel with the <c>ui_loading</c> barrel
/// heading, the localized stage line, a gold progress bar, the optional runtime detail, a hint and the
/// failure block (<c>ui_loading_failed</c> + runtime message + <c>ui_loading_retry</c>).
///
/// <para>The view is a plain <see cref="Control"/> so both hosts can share it: <see cref="LoadingScreen"/>
/// mounts it as a router page, <see cref="LoadingOverlay"/> hosts it in a persistent
/// <see cref="CanvasLayer"/> above the scene. All chrome comes from <see cref="UiChrome"/>/<see cref="UiPalette"/>
/// and all sizes from <see cref="UiMetrics"/>; no global theme or ProjectSettings entry is touched.</para>
///
/// <para><b>No text is baked in:</b> every label is refreshed through <see cref="UiL10n.Tr"/> by
/// <see cref="RefreshLocale"/> so a language switch while the screen is up re-localizes it.</para>
/// </summary>
public partial class LoadingView : Control {
    const string TitleKey = "ui_loading";
    const string TitleFallback = "LOADING ...";
    const string HintKey = "ui_loading_hint";
    const string HintFallback = "The route is being prepared; this usually takes a few seconds.";
    const string FailedKey = "ui_loading_failed";
    const string FailedFallback = "LOADING FAILED";
    const string RetryKey = "ui_loading_retry";
    const string RetryFallback = "RETRY";

    const float PanelWidthDesign = 1000f;
    const float PanelHeightDesign = 560f;

    readonly UiMetrics _metrics;
    readonly UiTextureCache? _textures;

    ColorRect? _backdrop;
    PanelContainer? _titleBanner;
    Label? _titleLabel;
    Label? _stageLabel;
    ProgressBar? _progressBar;
    Label? _percentLabel;
    Label? _detailLabel;
    Label? _hintLabel;
    VBoxContainer? _failedBox;
    Label? _failureMessage;
    Button? _retryButton;

    LoadingViewState _state = LoadingViewState.Loading;
    LoadingProgressHub.Stage _lastStage = LoadingProgressHub.Stage.Idle;
    string _failedMessage = string.Empty;
    bool _built;

    /// <summary>Creates the view and builds its widget tree.</summary>
    /// <param name="metrics">Responsive metrics supplied by the host.</param>
    /// <param name="textures">Optional DDS skin cache (the chrome falls back to flat colours).</param>
    /// <param name="withBackdrop">Add an opaque dark backdrop (used by the overlay; the router screen sits on UiRoot's own backdrop).</param>
    public LoadingView(UiMetrics metrics, UiTextureCache? textures = null, bool withBackdrop = true) {
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _textures = textures;
        Name = "LoadingView";
        Build(withBackdrop);
    }

    /// <summary>Current visual state (Loading / Ready / Failed).</summary>
    public LoadingViewState State => _state;

    /// <summary>Last hub stage applied to the view.</summary>
    public LoadingProgressHub.Stage Stage => _lastStage;

    /// <summary>Current progress bar value in 0…100.</summary>
    public double ProgressPercent => _progressBar?.Value ?? 0d;

    /// <summary>Localized stage line currently displayed.</summary>
    public string StageText => _stageLabel?.Text ?? string.Empty;

    /// <summary>Localized title currently displayed.</summary>
    public string TitleText => _titleLabel?.Text ?? string.Empty;

    /// <summary>Runtime detail line currently displayed (may be empty).</summary>
    public string DetailText => _detailLabel?.Text ?? string.Empty;

    /// <summary>Runtime failure message currently displayed (empty unless <see cref="State"/> is Failed).</summary>
    public string FailureMessage => _failureMessage?.Text ?? string.Empty;

    /// <summary>True when the failure block (heading + message + retry button) is visible.</summary>
    public bool IsFailureVisible => _failedBox?.Visible == true;

    /// <summary>True when the retry button is part of the visible failure block.</summary>
    public bool IsRetryVisible => IsFailureVisible && _retryButton?.Visible == true;

    /// <summary>Raised when the player activates the retry action.</summary>
    public event Action? RetryRequested;

    /// <summary>Design pixel size of the loading panel (used by the self-test).</summary>
    public Vector2 PanelSize => new(_metrics.PxFloat(PanelWidthDesign), _metrics.PxFloat(PanelHeightDesign));

    /// <summary>Applies a hub progress report: stage line, bar value, percentage and detail.</summary>
    public void Apply(LoadingProgressHub.Stage stage, float progress, string detail = "") {
        _lastStage = stage;
        if (stage == LoadingProgressHub.Stage.Failed) {
            SetFailed(string.IsNullOrEmpty(detail) ? _failedMessage : detail);
            return;
        }

        _state = LoadingViewState.Loading;
        _failedMessage = string.Empty;
        if (_failedBox != null) {
            _failedBox.Visible = false;
        }
        SetStageText(StageKey(stage), StageFallback(stage));
        SetProgress(progress);
        SetDetail(detail);
    }

    /// <summary>Shows the 100% completion state (the overlay hides shortly after this).</summary>
    public void SetReady() {
        _state = LoadingViewState.Ready;
        _lastStage = LoadingProgressHub.Stage.Ready;
        if (_failedBox != null) {
            _failedBox.Visible = false;
        }
        SetStageText("ui_loading_ready", "READY");
        SetProgress(1f);
        SetDetail(string.Empty);
    }

    /// <summary>Shows the failure state with the runtime message and the retry action.</summary>
    public void SetFailed(string message) {
        _state = LoadingViewState.Failed;
        _lastStage = LoadingProgressHub.Stage.Failed;
        _failedMessage = message ?? string.Empty;
        SetStageText(FailedKey, FailedFallback);
        if (_failureMessage != null) {
            _failureMessage.Text = _failedMessage;
        }
        if (_failedBox != null) {
            _failedBox.Visible = true;
        }
        if (_hintLabel != null) {
            _hintLabel.Visible = false;
        }
    }

    /// <summary>Returns to the initial (idle/zero progress) state without touching localized text caches.</summary>
    public void Reset() {
        _state = LoadingViewState.Loading;
        _lastStage = LoadingProgressHub.Stage.Idle;
        _failedMessage = string.Empty;
        if (_failedBox != null) {
            _failedBox.Visible = false;
        }
        if (_hintLabel != null) {
            _hintLabel.Visible = true;
        }
        if (_stageLabel != null) {
            _stageLabel.Text = string.Empty;
        }
        SetProgress(0f);
        SetDetail(string.Empty);
    }

    /// <summary>Re-localizes every cached string (called by the host on <c>LocaleChanged</c>).</summary>
    public void RefreshLocale() {
        if (_titleLabel != null) {
            _titleLabel.Text = UiL10n.Tr(TitleKey, TitleFallback);
        }
        if (_hintLabel != null) {
            _hintLabel.Text = UiL10n.Tr(HintKey, HintFallback);
        }
        if (_retryButton != null) {
            _retryButton.Text = UiL10n.Tr(RetryKey, RetryFallback);
        }
        if (_failedBox != null) {
            Label? heading = _failedBox.GetNodeOrNull<Label>("FailureHeading");
            if (heading != null) {
                heading.Text = UiL10n.Tr(FailedKey, FailedFallback);
            }
        }

        switch (_state) {
            case LoadingViewState.Failed:
                SetStageText(FailedKey, FailedFallback);
                break;
            case LoadingViewState.Ready:
                SetStageText("ui_loading_ready", "READY");
                break;
            default:
                SetStageText(StageKey(_lastStage), StageFallback(_lastStage));
                break;
        }
    }

    // ---------------------------------------------------------------- build

    void Build(bool withBackdrop) {
        if (_built) {
            return;
        }
        _built = true;
        Name = "LoadingView";
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;

        if (withBackdrop) {
            _backdrop = new ColorRect {
                Name = "LoadingBackdrop",
                Color = UiPalette.Backdrop,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            AddChild(_backdrop);
        }

        var center = new CenterContainer {
            Name = "LoadingCenter",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        Panel panel = UiChrome.MakePanel(_textures, _metrics, UiChromeFlavor.Dialog);
        panel.Name = "LoadingPanel";
        panel.CustomMinimumSize = PanelSize;
        panel.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
        panel.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        center.AddChild(panel);

        VBoxContainer body = UiChrome.MakePanelBody(_metrics, 40, 20);
        body.Name = "LoadingBody";
        panel.AddChild(body);

        _titleBanner = UiChrome.MakeBanner(_metrics, UiL10n.Tr(TitleKey, TitleFallback),
            HorizontalAlignment.Center, primary: true);
        _titleBanner.Name = "LoadingTitle";
        _titleLabel = _titleBanner.GetChildCount() > 0 ? _titleBanner.GetChild<Label>(0) : null;
        body.AddChild(_titleBanner);

        _stageLabel = new Label {
            Name = "StageLabel",
            Text = string.Empty,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.Off,
            CustomMinimumSize = new Vector2(0, _metrics.Px(46)),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _stageLabel.AddThemeFontSizeOverride("font_size", _metrics.TitleFontSize);
        _stageLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        body.AddChild(_stageLabel);

        body.AddChild(BuildProgressRow());

        _detailLabel = new Label {
            Name = "DetailLabel",
            Text = string.Empty,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(0, _metrics.Px(64)),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _detailLabel.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        _detailLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        body.AddChild(_detailLabel);

        _hintLabel = new Label {
            Name = "HintLabel",
            Text = UiL10n.Tr(HintKey, HintFallback),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hintLabel.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        _hintLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        body.AddChild(_hintLabel);

        body.AddChild(BuildFailureBlock());
    }

    Control BuildProgressRow() {
        var row = new HBoxContainer {
            Name = "ProgressRow",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        row.AddThemeConstantOverride("separation", _metrics.Px(18));

        _progressBar = new ProgressBar {
            Name = "ProgressBar",
            MinValue = 0d,
            MaxValue = 100d,
            Value = 0d,
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(0, _metrics.Px(36)),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _progressBar.AddThemeStyleboxOverride("background", MakeBarBox(UiPalette.WithAlpha(UiPalette.PanelBorder, 0.30f), UiPalette.PanelBorder));
        _progressBar.AddThemeStyleboxOverride("fill", MakeBarBox(UiPalette.HudBar, UiPalette.HudBar));
        row.AddChild(_progressBar);

        _percentLabel = new Label {
            Name = "PercentLabel",
            Text = "0%",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            CustomMinimumSize = new Vector2(_metrics.Px(120), 0),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _percentLabel.AddThemeFontSizeOverride("font_size", _metrics.TitleFontSize);
        _percentLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        row.AddChild(_percentLabel);
        return row;
    }

    Control BuildFailureBlock() {
        _failedBox = new VBoxContainer {
            Name = "FailedBox",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _failedBox.AddThemeConstantOverride("separation", _metrics.Px(14));

        var heading = new Label {
            Name = "FailureHeading",
            Text = UiL10n.Tr(FailedKey, FailedFallback),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        heading.AddThemeFontSizeOverride("font_size", _metrics.TitleFontSize);
        heading.AddThemeColorOverride("font_color", UiPalette.Danger);
        _failedBox.AddChild(heading);

        _failureMessage = new Label {
            Name = "FailureMessage",
            Text = string.Empty,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(0, _metrics.Px(58)),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _failureMessage.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        _failureMessage.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        _failedBox.AddChild(_failureMessage);

        var buttonCenter = new CenterContainer {
            Name = "RetryCenter",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _retryButton = UiChrome.MakeButton(_textures, _metrics, UiL10n.Tr(RetryKey, RetryFallback), primary: true);
        _retryButton.Name = "RetryButton";
        _retryButton.CustomMinimumSize = new Vector2(_metrics.Px(300), _metrics.Px(72));
        _retryButton.Pressed += () => RetryRequested?.Invoke();
        buttonCenter.AddChild(_retryButton);
        _failedBox.AddChild(buttonCenter);
        return _failedBox;
    }

    StyleBoxFlat MakeBarBox(Color background, Color border) {
        var box = new StyleBoxFlat {
            BgColor = background,
            BorderColor = border,
        };
        int radius = _metrics.Px(6);
        box.SetCornerRadiusAll(radius);
        box.SetBorderWidthAll(Mathf.Max(1, _metrics.Px(1)));
        return box;
    }

    // ---------------------------------------------------------------- helpers

    void SetStageText(string key, string fallback) {
        if (_stageLabel != null) {
            _stageLabel.Text = UiL10n.Tr(key, fallback);
        }
    }

    void SetProgress(float progress) {
        float clamped = Mathf.Clamp(progress, 0f, 1f);
        if (_progressBar != null) {
            _progressBar.Value = clamped * 100d;
        }
        if (_percentLabel != null) {
            _percentLabel.Text = $"{Mathf.RoundToInt(clamped * 100f)}%";
        }
    }

    void SetDetail(string detail) {
        if (_detailLabel != null) {
            _detailLabel.Text = detail ?? string.Empty;
        }
    }

    /// <summary>Translation key for a hub stage (missing catalog entries fall back to English).</summary>
    public static string StageKey(LoadingProgressHub.Stage stage) => stage switch {
        LoadingProgressHub.Stage.Route => "ui_loading_route",
        LoadingProgressHub.Stage.Map => "ui_loading_map",
        LoadingProgressHub.Stage.Chunks => "ui_loading_chunks",
        LoadingProgressHub.Stage.Vehicle => "ui_loading_vehicle",
        LoadingProgressHub.Stage.Settling => "ui_loading_settling",
        LoadingProgressHub.Stage.Ready => "ui_loading_ready",
        LoadingProgressHub.Stage.Failed => FailedKey,
        _ => TitleKey,
    };

    /// <summary>English fallback for a hub stage (used when the catalog has no entry).</summary>
    public static string StageFallback(LoadingProgressHub.Stage stage) => stage switch {
        LoadingProgressHub.Stage.Route => "READING ROUTE DATA",
        LoadingProgressHub.Stage.Map => "LOADING THE MAP",
        LoadingProgressHub.Stage.Chunks => "STREAMING WORLD CHUNKS",
        LoadingProgressHub.Stage.Vehicle => "SPAWNING THE BUS",
        LoadingProgressHub.Stage.Settling => "SETTLING THE VEHICLE",
        LoadingProgressHub.Stage.Ready => "READY",
        LoadingProgressHub.Stage.Failed => FailedFallback,
        _ => TitleFallback,
    };
}
