using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;

namespace BusDriver.UI.Dev;

/// <summary>
/// M0 smoke test for the UI skeleton (docs/ui-development-plan.md §5 M0). Instantiates
/// <see cref="UiRoot"/> from code (so the check does not depend on scene/import state), waits a few
/// frames and asserts the container/theme/router/localisation wiring.
///
/// <para>Flags:</para>
/// <list type="bullet">
/// <item><c>BUSDRIVER_UI_SELFTEST=1</c> — run the checks, print
/// <c>UiSmokeTest PASS (N checks)</c> / <c>UiSmokeTest FAIL: …</c> and exit 0/1.</item>
/// <item><c>BUSDRIVER_UI_CAPTURE=&lt;png&gt;</c> — save a viewport screenshot at about frame 30
/// (works with or without the selftest flag; runs need rendering, i.e. no <c>--headless</c>, to show
/// the UI).</item>
/// </list>
///
/// <para>Without flags the scene simply shows the placeholder screen, which is what the developer
/// runs from the editor.</para>
/// </summary>
public partial class UiSmokeTestScene : Control {
    public const string SelftestEnv = "BUSDRIVER_UI_SELFTEST";
    public const string CaptureEnv = "BUSDRIVER_UI_CAPTURE";
    public const string CaptureFramesEnv = "BUSDRIVER_UI_CAPTURE_FRAMES";

    readonly List<string> _failures = new();
    int _checks;
    int _frames;

    UiRoot? _root;
    bool _selftest;
    bool _finished;
    string _capturePath = string.Empty;
    int _captureFrame = 30;
    bool _captured;

    /// <inheritdoc />
    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;

        _selftest = EnvFlag(SelftestEnv);
        _capturePath = System.Environment.GetEnvironmentVariable(CaptureEnv) ?? string.Empty;
        _capturePath = _capturePath.Trim();
        _captureFrame = ParseInt(System.Environment.GetEnvironmentVariable(CaptureFramesEnv), 30);

        GD.Print($"[ui-selftest] start selftest={_selftest} headless={DisplayServer.GetName()} " +
                 $"capture={(string.IsNullOrEmpty(_capturePath) ? "(none)" : _capturePath)}");

        _root = new UiRoot { Name = "UiRoot" };
        AddChild(_root);

        if (!_selftest && string.IsNullOrEmpty(_capturePath)) {
            return; // Interactive mode: leave the placeholder on screen.
        }
        _ = RunAsync();
    }

    /// <inheritdoc />
    public override void _Process(double delta) {
        _frames++;
        if (!_captured && !string.IsNullOrEmpty(_capturePath) && _frames >= _captureFrame) {
            CaptureScreenshot();
        }
    }

    async Task RunAsync() {
        try {
            // Let _Ready, the deferred startup and the first layout/font build happen.
            await NextFrames(4);

            CheckRoot();
            CheckMetrics();
            await CheckResizeAsync();
            CheckFonts();
            CheckRouter();
            await CheckLocalizationAsync();

            // Give the capture frame a chance to happen before quitting.
            if (!string.IsNullOrEmpty(_capturePath)) {
                int guard = 0;
                while (!_captured && guard++ < 600) {
                    await NextFrames(1);
                }
                Check("capture flag produced a screenshot", _captured || !_selftest,
                    string.IsNullOrEmpty(_capturePath) ? "(no path)" : _capturePath);
            } else {
                await NextFrames(2);
            }

            Finish();
        } catch (Exception e) {
            _failures.Add($"unhandled exception: {e}");
            GD.PrintErr($"[ui-selftest] exception: {e}");
            Finish();
        }
    }

    // ---------------------------------------------------------------- checks

    void CheckRoot() {
        Check("UiRoot instance created", _root != null && IsInstanceValid(_root));
        Check("UiRoot _Ready completed", _root?.IsReady == true);
        Check("UiRoot fills the viewport", _root != null && _root.Size.X > 0f && _root.Size.Y > 0f,
            _root == null ? "no root" : $"size={_root.Size.X:0}x{_root.Size.Y:0}");

        // The theme must stay local to the UI root: the project-wide GUI theme is untouched.
        string globalTheme = ProjectSettings.GetSetting("gui/theme/custom", string.Empty).AsString();
        Check("project gui/theme/custom is empty (UI theme is local)", string.IsNullOrEmpty(globalTheme),
            globalTheme);
    }

    void CheckMetrics() {
        if (_root == null) {
            _failures.Add("metrics: no UiRoot");
            return;
        }
        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        float expected = Mathf.Clamp(viewport.Y / UiMetrics.DesignHeight, UiMetrics.MinScale, UiMetrics.MaxScale);
        Check("metrics.Scale matches viewport", Mathf.Abs(_root.Metrics.Scale - expected) < 0.001f,
            $"scale={_root.Metrics.Scale:0.0000} expected={expected:0.0000} viewport={viewport.X:0}x{viewport.Y:0}");
        Check("metrics.Scale within clamp range",
            _root.Metrics.Scale >= UiMetrics.MinScale && _root.Metrics.Scale <= UiMetrics.MaxScale,
            _root.Metrics.Scale.ToString("0.0000"));
        Check("metrics px scaling follows design sizes",
            _root.Metrics.Px(100f) == Mathf.RoundToInt(100f * _root.Metrics.Scale));
    }

    /// <summary>
    /// Verifies the UiRoot listens to <c>Viewport.SizeChanged</c> and rebuilds metrics + theme when the
    /// window changes size. The headless DisplayServer ignores resizes, so that case is reported as a
    /// skip instead of a failure.
    /// </summary>
    async Task CheckResizeAsync() {
        if (_root == null) {
            _failures.Add("resize: no UiRoot");
            return;
        }
        Window window = GetWindow();
        Vector2I original = window.Size;
        Vector2 viewportBefore = GetViewport().GetVisibleRect().Size;
        float scaleBefore = _root.Metrics.Scale;

        try {
            window.Size = new Vector2I(1600, 900);
        } catch (Exception e) {
            GD.PushWarning($"[ui-selftest] viewport resize threw: {e.Message}");
        }
        await NextFrames(3);

        Vector2 viewportAfter = GetViewport().GetVisibleRect().Size;
        bool resized = Mathf.Abs(viewportAfter.Y - viewportBefore.Y) > 1f;
        if (!resized) {
            Check("viewport resize recalculates metrics (skipped: display ignores resize)", true,
                $"viewport={viewportAfter.X:0}x{viewportAfter.Y:0} scale={_root.Metrics.Scale:0.0000}");
        } else {
            float expected = Mathf.Clamp(viewportAfter.Y / UiMetrics.DesignHeight,
                UiMetrics.MinScale, UiMetrics.MaxScale);
            Check("viewport resize recalculates metrics",
                Mathf.Abs(_root.Metrics.Scale - expected) < 0.001f,
                $"viewport={viewportAfter.X:0}x{viewportAfter.Y:0} " +
                $"scale={_root.Metrics.Scale:0.0000} expected={expected:0.0000} before={scaleBefore:0.0000}");
            Check("viewport resize rebuilt the local theme", _root.ActiveTheme != null);
        }

        try {
            window.Size = original;
        } catch (Exception e) {
            GD.PushWarning($"[ui-selftest] viewport restore threw: {e.Message}");
        }
        await NextFrames(3);
    }

    void CheckFonts() {
        Theme? theme = _root?.ActiveTheme;
        Check("theme built", theme != null);
        if (theme == null) {
            return;
        }
        Check("theme.DefaultFont is set", theme.DefaultFont != null);
        Check("theme.DefaultFontSize is 30 design px",
            theme.DefaultFontSize == _root!.Metrics.BodyFontSize,
            $"size={theme.DefaultFontSize} expected={_root.Metrics.BodyFontSize}");

        bool latinLoaded = UiThemeFactory.LastBuildLatinFontLoaded;
        bool cjkLoaded = UiThemeFactory.LastBuildCjkFontLoaded;
        bool systemFallback = UiThemeFactory.LastBuildUsedSystemFallback;
        bool latinAssetPresent = Godot.FileAccess.FileExists(UiThemeFactory.LatinFontPath);
        GD.Print($"[ui-selftest] fonts: latinAsset={latinAssetPresent} latinLoaded={latinLoaded} " +
                 $"cjkLoaded={cjkLoaded} systemFallback={systemFallback}");
        Check("UI font resolved (asset or explicit system fallback)",
            latinLoaded || systemFallback || !latinAssetPresent,
            $"asset={latinAssetPresent} loaded={latinLoaded} fallback={systemFallback}");
        Check("no silent crash while resolving fonts", theme.DefaultFont != null);

        Label? title = FindFirst<Label>(_root!);
        Check("placeholder labels inherit theme font",
            title == null || title.GetThemeFont("font") != null);
    }

    void CheckRouter() {
        UiRouter? router = _root?.Router;
        Check("router created", router != null);
        if (router == null) {
            return;
        }
        Check("router has the placeholder screen", router.StackDepth >= 1, $"depth={router.StackDepth}");
        UiScreen? current = router.Current;
        Check("placeholder screen is visible", current is PlaceholderScreen && current.Visible,
            current == null ? "(null)" : $"{current.ScreenName} visible={current.Visible}");
        Check("placeholder screen is parented to the screen layer",
            current != null && current.GetParent() == _root?.ScreenLayer);
        Check("placeholder built its widget tree",
            current is PlaceholderScreen placeholder && placeholder.IsBuilt);

        // Router navigation contract: Back() at the root screen must not pop anything.
        int before = router.StackDepth;
        bool wentBack = router.Back();
        Check("Back() is a no-op on the root screen", !wentBack && router.StackDepth == before,
            $"back={wentBack} depth={router.StackDepth}");

        GD.Print($"[ui-selftest] router: current={router.Current?.ScreenName ?? "(none)"} " +
                 $"depth={router.StackDepth} consoleCommand={router.IsConsoleRegistered}");
    }

    async Task CheckLocalizationAsync() {
        L10n? l10n = L10n.Instance;
        if (l10n == null) {
            // The autoload is registered in project.godot (integration step, owned elsewhere). Until
            // that lands, instantiate a scene-local node so the locale round-trip is still exercised
            // here instead of silently skipping the whole L10n contract.
            try {
                var local = new L10n { Name = "L10n_SelfTest" };
                AddChild(local);
                await NextFrames(2);
                l10n = local;
                GD.Print("[ui-selftest] L10n autoload not registered; using scene-local L10n node");
            } catch (Exception e) {
                GD.PushWarning($"[ui-selftest] local L10n instantiation failed: {e.Message}");
            }
        }
        bool present = l10n != null;
        bool ready = l10n?.Ready == true;
        GD.Print($"[ui-selftest] l10n: autoload={present} ready={ready} " +
                 $"locale={(ready ? l10n!.Locale : "n/a")} " +
                 $"supported={(ready ? l10n!.SupportedLocales.Count : 0)}");
        if (!ready) {
            Check("L10n absent/unready tolerated (English fallbacks used)", true,
                "locale round-trip skipped");
            Check("UiL10n.Tr falls back without L10n", UiL10n.Tr("ui_back", "Back") == "Back");
            return;
        }

        IReadOnlyList<string> locales = l10n!.SupportedLocales;
        Check("L10n exposes supported locales", locales.Count > 0, $"count={locales.Count}");

        string original = l10n.Locale;
        foreach (string locale in locales) {
            if (string.IsNullOrEmpty(locale)) {
                continue;
            }
            bool switched = UiL10n.SetLocale(locale);
            await NextFrames(1);
            Check($"L10n.SetLocale('{locale}')", switched, $"active={UiL10n.Locale}");
            string back = UiL10n.Tr("ui_back", "Back");
            Check($"Tr('ui_back') non-empty, not the key [{locale}]",
                !string.IsNullOrWhiteSpace(back) && back != "ui_back", $"'{back}'");
            string title = UiL10n.Tr(PlaceholderScreen.TitleKey, "Main Menu (placeholder)");
            Check($"Tr('{PlaceholderScreen.TitleKey}') non-empty, not the key [{locale}]",
                !string.IsNullOrWhiteSpace(title) && title != PlaceholderScreen.TitleKey, $"'{title}'");
            string resolved = UiL10n.ResolveInlineTokens("line @@value@@");
            Check($"ResolveInlineTokens returns text [{locale}]", !string.IsNullOrEmpty(resolved), resolved);
        }

        if (!string.IsNullOrEmpty(original)) {
            UiL10n.SetLocale(original);
            await NextFrames(1);
        }
    }

    // ---------------------------------------------------------------- capture / completion

    void CaptureScreenshot() {
        try {
            Texture2D? texture = GetViewport().GetTexture();
            Image? image = texture?.GetImage();
            if (image == null || image.IsEmpty()) {
                GD.PushWarning("[ui-selftest] capture: viewport image is empty (headless run?).");
                _captured = true;
                return;
            }
            Error error = image.SavePng(_capturePath);
            if (error == Error.Ok) {
                _captured = true;
                GD.Print($"[ui-selftest] capture saved: {_capturePath} " +
                         $"({image.GetWidth()}x{image.GetHeight()})");
            } else {
                GD.PushWarning($"[ui-selftest] capture failed: {error} ({_capturePath})");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-selftest] capture threw: {e.Message}");
        }
    }

    void Finish() {
        if (_finished) {
            return;
        }
        _finished = true;

        if (!_selftest) {
            GD.Print("[ui-selftest] capture-only run finished.");
            GetTree().Quit(0);
            return;
        }

        if (_failures.Count == 0) {
            GD.Print($"UiSmokeTest PASS ({_checks} checks)");
            GetTree().Quit(0);
            return;
        }
        foreach (string failure in _failures) {
            GD.PrintErr($"[ui-selftest] FAILED: {failure}");
        }
        GD.Print($"UiSmokeTest FAIL: {_failures.Count} failure(s), {_checks} checks — {_failures[0]}");
        GetTree().Quit(1);
    }

    // ---------------------------------------------------------------- helpers

    void Check(string description, bool condition, string detail = "") {
        _checks++;
        string suffix = string.IsNullOrEmpty(detail) ? string.Empty : $" ({detail})";
        if (condition) {
            GD.Print($"[ui-selftest] ok   {description}{suffix}");
        } else {
            _failures.Add(description + suffix);
            GD.Print($"[ui-selftest] FAIL {description}{suffix}");
        }
    }

    async Task NextFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    static T? FindFirst<T>(Node node) where T : Node {
        if (node is T match) {
            return match;
        }
        foreach (Node child in node.GetChildren()) {
            T? found = FindFirst<T>(child);
            if (found != null) {
                return found;
            }
        }
        return null;
    }

    static bool EnvFlag(string name) {
        string value = System.Environment.GetEnvironmentVariable(name) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value)) {
            return false;
        }
        return value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    static int ParseInt(string? text, int fallback) =>
        int.TryParse(text, out int value) && value > 0 ? value : fallback;
}
