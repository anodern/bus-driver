using System;
using BusDriver.Game;
using Godot;

namespace BusDriver.UI.Loading;

/// <summary>Visual state of the loading screen.</summary>
public enum LoadingViewState {
    Loading,
    Ready,
    Failed,
}

/// <summary>
/// Transit Cockpit loading view shared by <see cref="LoadingScreen"/> and <see cref="LoadingOverlay"/>:
/// atmospheric dark carbon backdrop with a sleek lower-centered glass loading card, slim amber
/// progress bar, tabular percentage readout, driving hint and red-accented failure/retry panel.
///
/// <para>Preserves the exact <c>LoadingCenter/LoadingPanel/LoadingBody/FailedBox/RetryCenter/RetryButton</c>
/// node path asserted by <see cref="LoadingPreviewScene"/>.</para>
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
    const string BackgroundMaterial = "/material/ui/intro/background.mat";

    const float PanelWidthDesign = 820f;
    const float PanelHeightDesign = 250f;

    readonly UiMetrics _metrics;
    readonly UiTextureCache? _textures;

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

    public LoadingView(UiMetrics metrics, UiTextureCache? textures = null, bool withBackdrop = true) {
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _textures = textures;
        Name = "LoadingView";
        Build(withBackdrop);
    }

    public LoadingViewState State => _state;
    public LoadingProgressHub.Stage Stage => _lastStage;
    public double ProgressPercent => _progressBar?.Value ?? 0d;
    public string StageText => _stageLabel?.Text ?? string.Empty;
    public string TitleText => _titleLabel?.Text ?? string.Empty;
    public string DetailText => _detailLabel?.Text ?? string.Empty;
    public string FailureMessage => _failureMessage?.Text ?? string.Empty;
    public bool IsFailureVisible => _failedBox?.Visible == true;
    public bool IsRetryVisible => IsFailureVisible && _retryButton?.Visible == true;

    public event Action? RetryRequested;

    public Vector2 PanelSize => new(_metrics.PxFloat(PanelWidthDesign), _metrics.PxFloat(PanelHeightDesign));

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
        if (_hintLabel != null) {
            _hintLabel.Visible = true;
        }
        SetStageText(StageKey(stage), StageFallback(stage));
        SetProgress(progress);
        SetDetail(detail);
    }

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
            UiChrome.AddBackdrop(this, _textures, BackgroundMaterial, artworkOpacity: 0.22f);
        }

        var center = new CenterContainer {
            Name = "LoadingCenter",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        Panel panel = UiChrome.MakePanel(_textures, _metrics, UiChromeFlavor.Dialog, accentTop: true);
        panel.Name = "LoadingPanel";
        panel.CustomMinimumSize = PanelSize;
        panel.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
        panel.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        center.AddChild(panel);

        VBoxContainer body = UiChrome.MakePanelBody(_metrics, 32, 16);
        body.Name = "LoadingBody";
        panel.AddChild(body);

        // Header row: overline title on left + bold tabular percent on right.
        var headerRow = new HBoxContainer {
            Name = "LoadingHeader",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        headerRow.AddThemeConstantOverride("separation", _metrics.Px(12));
        body.AddChild(headerRow);

        var titleCol = new VBoxContainer {
            Name = "TitleCol",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        titleCol.AddThemeConstantOverride("separation", _metrics.Px(4));
        headerRow.AddChild(titleCol);

        _titleLabel = new Label {
            Name = "TitleLabel",
            Text = UiL10n.Tr(TitleKey, TitleFallback),
            AutowrapMode = TextServer.AutowrapMode.Off,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _titleLabel.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _titleLabel.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        _titleLabel.AddThemeColorOverride("font_color", UiPalette.Accent);
        titleCol.AddChild(_titleLabel);

        _stageLabel = new Label {
            Name = "StageLabel",
            Text = string.Empty,
            AutowrapMode = TextServer.AutowrapMode.Off,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _stageLabel.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _stageLabel.AddThemeFontSizeOverride("font_size", _metrics.HeadingFontSize);
        _stageLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        titleCol.AddChild(_stageLabel);

        _percentLabel = new Label {
            Name = "PercentLabel",
            Text = "0%",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            CustomMinimumSize = new Vector2(_metrics.Px(110), 0),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _percentLabel.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
        _percentLabel.AddThemeFontSizeOverride("font_size", _metrics.HeroFontSize);
        _percentLabel.AddThemeColorOverride("font_color", UiPalette.Accent);
        headerRow.AddChild(_percentLabel);

        // Sleek slim amber progress bar.
        _progressBar = new ProgressBar {
            Name = "ProgressBar",
            MinValue = 0d,
            MaxValue = 100d,
            Value = 0d,
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(0, _metrics.Px(10)),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _progressBar.AddThemeStyleboxOverride("background", MakeBarBox(UiPalette.Track));
        _progressBar.AddThemeStyleboxOverride("fill", MakeBarBox(UiPalette.Accent));
        body.AddChild(_progressBar);

        // Runtime detail + tip strip.
        _detailLabel = new Label {
            Name = "DetailLabel",
            Text = string.Empty,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _detailLabel.AddThemeFontOverride("font", UiThemeFactory.TabularFont);
        _detailLabel.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        _detailLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        body.AddChild(_detailLabel);

        body.AddChild(new HSeparator { Name = "TipRule" });

        _hintLabel = new Label {
            Name = "HintLabel",
            Text = UiL10n.Tr(HintKey, HintFallback),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hintLabel.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        _hintLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        body.AddChild(_hintLabel);

        body.AddChild(BuildFailureBlock());
    }

    Control BuildFailureBlock() {
        _failedBox = new VBoxContainer {
            Name = "FailedBox",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _failedBox.AddThemeConstantOverride("separation", _metrics.Px(12));

        var heading = new Label {
            Name = "FailureHeading",
            Text = UiL10n.Tr(FailedKey, FailedFallback),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        heading.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        heading.AddThemeFontSizeOverride("font_size", _metrics.TitleFontSize);
        heading.AddThemeColorOverride("font_color", UiPalette.Danger);
        _failedBox.AddChild(heading);

        _failureMessage = new Label {
            Name = "FailureMessage",
            Text = string.Empty,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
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
        _retryButton.CustomMinimumSize = new Vector2(_metrics.Px(220), _metrics.Px(48));
        _retryButton.Pressed += () => RetryRequested?.Invoke();
        buttonCenter.AddChild(_retryButton);
        _failedBox.AddChild(buttonCenter);
        return _failedBox;
    }

    StyleBoxFlat MakeBarBox(Color background) {
        var box = new StyleBoxFlat {
            BgColor = background,
        };
        box.SetCornerRadiusAll(_metrics.Px(5));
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
            _detailLabel.Visible = !string.IsNullOrEmpty(_detailLabel.Text);
        }
    }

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
