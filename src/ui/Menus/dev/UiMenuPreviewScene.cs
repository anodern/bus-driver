using System;
using System.Threading.Tasks;
using Godot;

namespace BusDriver.UI.Menus.dev;

/// <summary>
/// Dev preview host for the M1 menus (<c>scenes/dev/UiMenuPreview.tscn</c>): boots a <see cref="UiRoot"/>
/// with <see cref="MainMenuScreen"/> as the initial screen so the menu can be inspected/captured without
/// touching <c>project.godot</c> or waiting for the M1 registry wiring.
///
/// <para>Environment flags: <c>BUSDRIVER_UI_MENU=main|intro|about</c> selects the preview target,
/// <c>BUSDRIVER_UI_MENU_CAPTURE=&lt;png&gt;</c> saves a viewport screenshot around frame 30 (windowed runs only —
/// headless cannot render), <c>BUSDRIVER_UI_MENU_CAPTURE_FRAMES</c> overrides that frame, and
/// <c>BUSDRIVER_UI_MENU_SELFTEST=1</c> asserts the built widget tree and exits 0/1.</para>
/// </summary>
public partial class UiMenuPreviewScene : Control {
    const string EnvMenu = "BUSDRIVER_UI_MENU";
    const string EnvCapture = "BUSDRIVER_UI_MENU_CAPTURE";
    const string EnvCaptureFrames = "BUSDRIVER_UI_MENU_CAPTURE_FRAMES";
    const string EnvSelftest = "BUSDRIVER_UI_MENU_SELFTEST";

    UiRoot? _root;
    bool _captureShot;
    bool _selftestRunning;
    int _frames;
    int _captureFrame = 30;
    int _checks;
    int _failures;
    string? _capturePath;
    string _preview = "main";

    /// <inheritdoc />
    public override void _Ready() {
        _preview = (System.Environment.GetEnvironmentVariable(EnvMenu) ?? "main").Trim().ToLowerInvariant();
        _capturePath = System.Environment.GetEnvironmentVariable(EnvCapture);
        if (!string.IsNullOrWhiteSpace(_capturePath)) {
            _capturePath = _capturePath.Trim();
        }
        string framesValue = System.Environment.GetEnvironmentVariable(EnvCaptureFrames) ?? string.Empty;
        if (int.TryParse(framesValue, out int frames) && frames > 0) {
            _captureFrame = frames;
        }
        _selftestRunning = System.Environment.GetEnvironmentVariable(EnvSelftest) == "1";

        _root = new UiRoot {
            Name = "UiRoot",
            InitialScreenFactory = static () => new MainMenuScreen(),
        };
        AddChild(_root);

        if (_selftestRunning || _preview != "main") {
            _ = ConfigureAsync();
        }
    }

    async Task ConfigureAsync() {
        await WaitFramesAsync(3);
        if (_root?.Router == null) {
            if (_selftestRunning) {
                Fail("UiRoot router unavailable");
                Finish();
            }
            return;
        }

        _root.Router.Register(IntroScreen.ScreenKey, static () => new IntroScreen());
        if (_preview == "intro") {
            _root.Router.ShowByName(IntroScreen.ScreenKey);
        } else if (_preview == "about" && _root.Router.Current is MainMenuScreen menu) {
            menu.ShowCreditsForPreview();
        }

        if (_selftestRunning) {
            RunSelftest();
        }
    }

    void RunSelftest() {
        Check(_root != null, "UiRoot instance created");
        Check(_root?.IsReady == true, "UiRoot ready");
        Check(_root?.Theme != null, "local theme assigned on UiRoot");
        Check(_root?.Router != null, "router available");

        UiScreen? screen = _root?.Router?.Current;
        Check(screen is MainMenuScreen, "main menu is the current screen");
        Check(screen?.Visible == true, "main menu visible");

        if (screen is MainMenuScreen menu) {
            Check(menu.IsBuilt, "main menu BuildUi ran");
            Button? play = menu.GetNodeOrNull<Button>("PageMargin/Page/Content/MenuPanel/MenuContent/Actions/Action0");
            Check(play != null, "PLAY button exists");
            Check(play != null && !string.IsNullOrEmpty(play.Text), "PLAY button has text");
            Check(menu.GetNodeOrNull<Panel>("PageMargin/Page/Content/CreditsPanel") != null, "credits panel exists");
            Check(menu.GetNodeOrNull<RichTextLabel>(
                "PageMargin/Page/Content/CreditsPanel/CreditsContent/CreditsText") != null, "credits text built");
        }

        if (_preview == "intro") {
            Check(_root?.Router?.Current is IntroScreen, "intro screen shown");
        }
        if (_preview == "about" && screen is MainMenuScreen aboutMenu) {
            Check(aboutMenu.GetNodeOrNull<CreditsOverlay>("CreditsOverlay")?.Visible == true, "credits overlay open");
        }
        Finish();
    }

    void Check(bool condition, string label) {
        _checks++;
        if (condition) {
            GD.Print($"[ui-menu-preview] ok: {label}");
        } else {
            Fail(label);
        }
    }

    void Fail(string label) {
        _checks++;
        _failures++;
        GD.PrintErr($"[ui-menu-preview] FAIL: {label}");
    }

    void Finish() {
        if (_failures == 0) {
            GD.Print($"UiMenuPreview PASS ({_checks} checks)");
            GetTree().Quit(0);
        } else {
            GD.Print($"UiMenuPreview FAIL: {_failures} of {_checks} checks failed");
            GetTree().Quit(1);
        }
    }

    /// <inheritdoc />
    public override void _Process(double delta) {
        _frames++;
        if (_capturePath == null || _captureShot || _frames < _captureFrame) {
            return;
        }
        _captureShot = true;
        try {
            Image image = GetViewport().GetTexture().GetImage();
            Error error = image.SavePng(_capturePath);
            if (error != Error.Ok) {
                GD.PushWarning($"[ui-menu-preview] saving screenshot failed: {error}");
            } else {
                GD.Print($"[ui-menu-preview] screenshot saved: {_capturePath}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-menu-preview] screenshot failed: {e.Message}");
        }
        GetTree().Quit(0);
    }

    static async Task WaitFramesAsync(int count) {
        SceneTree tree = Engine.GetMainLoop() as SceneTree ?? throw new InvalidOperationException("no SceneTree");
        for (int i = 0; i < count; i++) {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
    }
}
