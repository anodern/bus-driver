using System;
using BusDriver.Game;
using Godot;

namespace BusDriver.UI.Loading;

/// <summary>
/// Router page for the loading state (<c>ScreenKey = "loading"</c>). It mounts the same
/// <see cref="LoadingView"/> as <see cref="LoadingOverlay"/> so the parse screen is available to the
/// debug console (<c>ui loading</c>) and to the dev preview scene without a cross-scene overlay.
///
/// <para>The screen mirrors <see cref="LoadingProgressHub"/> while it is shown; if it is opened after a
/// launch failed or completed it renders that state directly. Its retry action returns to the previous
/// router screen (the menu), so a failed launch can be recovered without restarting the game.</para>
/// </summary>
public partial class LoadingScreen : UiScreen {
    /// <summary>Screen id used by the router and the <c>ui</c> console command.</summary>
    public const string ScreenKey = "loading";

    /// <inheritdoc />
    public override string ScreenName => ScreenKey;

    LoadingView? _view;
    bool _subscribed;

    /// <summary>Child view (null before <see cref="UiScreen.BuildUi"/> ran).</summary>
    public LoadingView? View => _view;

    /// <summary>Registers the lazy factory with the router (idempotent).</summary>
    public static void RegisterInto(UiRouter? router) {
        router?.Register(ScreenKey, static () => new LoadingScreen());
    }

    /// <inheritdoc />
    public override void BuildUi() {
        base.BuildUi();
        _view = new LoadingView(Metrics, Textures, withBackdrop: false);
        _view.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _view.RetryRequested += OnRetryPressed;
        AddChild(_view);

        LoadingProgressHub.Changed += OnProgressChanged;
        LoadingProgressHub.Completed += OnCompleted;
        LoadingProgressHub.FailedEvent += OnFailed;
        _subscribed = true;
    }

    /// <inheritdoc />
    public override void OnShow() {
        SyncFromHub();
    }

    /// <inheritdoc />
    public override void OnLocaleChanged() {
        _view?.RefreshLocale();
        SyncFromHub();
    }

    /// <inheritdoc />
    public override void OnThemeChanged(Theme theme) {
        _view?.RefreshLocale();
    }

    public override void _ExitTree() {
        if (_subscribed) {
            LoadingProgressHub.Changed -= OnProgressChanged;
            LoadingProgressHub.Completed -= OnCompleted;
            LoadingProgressHub.FailedEvent -= OnFailed;
            _subscribed = false;
        }
    }

    void SyncFromHub() {
        if (_view == null) {
            return;
        }
        switch (LoadingProgressHub.CurrentStage) {
            case LoadingProgressHub.Stage.Failed:
                _view.SetFailed(LoadingProgressHub.Detail);
                break;
            case LoadingProgressHub.Stage.Ready:
                _view.SetReady();
                break;
            default:
                _view.Reset();
                _view.Apply(LoadingProgressHub.CurrentStage, LoadingProgressHub.Progress, LoadingProgressHub.Detail);
                break;
        }
    }

    void OnProgressChanged(LoadingProgressHub.Stage stage, float progress) {
        _view?.Apply(stage, progress, LoadingProgressHub.Detail);
    }

    void OnCompleted() {
        _view?.SetReady();
    }

    void OnFailed(string message) {
        _view?.SetFailed(message);
    }

    void OnRetryPressed() {
        try {
            if (Router != null && Router.Back()) {
                LoadingProgressHub.Reset();
                return;
            }
        } catch (Exception e) {
            GD.PushWarning($"[loading] retry back navigation failed: {e.Message}");
        }
        LoadingProgressHub.Reset();
    }
}
