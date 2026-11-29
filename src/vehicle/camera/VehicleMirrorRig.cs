using System;
using BusDriver.ConsoleHosts;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// M2-23 rear-view mirrors: two live rear cameras rendered into the left/right HUD "PIP" panes of
/// the original Bus Driver HUD.
///
/// <para><b>Original evidence (data, not guesswork).</b> <c>base/ui/ghud.sii</c> defines two
/// <c>ui_pip</c> units with <c>mirror: true</c> — <c>PIP-left</c> (line 4700) and <c>PIP-right</c>
/// (line 4816). On the 1024x768 HUD the left pane occupies x 9..181 / y 303..633 and the right pane
/// x 843..1015 / y 303..633 (172x330 each), framed by a 188x344 <c>ui::group</c> with a 10 px inset
/// <c>frame_common</c>. The exe has a <c>mirror_camera</c> unit class and <c>interior_mirror_left/right</c>
/// fields in <c>driveable_vehicle_data</c>, plus <c>mirror_left</c>/<c>mirror_right</c> impulses and a
/// <c>hud_mirror</c> action. <b>However</b>, the shipped data has no <c>mirror_camera</c> unit (only
/// front/behind/door/driver/start/up) and no <c>interior_mirror_*</c> value on any of the 19 buses, so
/// the original mirror pose/FOV is <b>unknown</b>. Everything marked <c>APPROX</c> below is an
/// approximation chosen for this port, not recovered behaviour.</para>
///
/// <para><b>Why live cameras instead of a mirror material.</b> Only XML6125 ships a mirror surface
/// material (<c>vehicle/driveable/XML6125/mirror.dif_spec.add.env.mat</c>, a static env-reflection
/// surface); the other 18 buses have no mirror mesh/material to hook a planar reflection into. The
/// original HUD also has dedicated PIP panes, so a per-side <see cref="SubViewport"/> camera is both
/// simpler and closer to the data.</para>
///
/// <para><b>Layout.</b> Anchors are the ghud.sii proportions at a 1024x768 design size. A uniform
/// scale <c>min(viewportW/1024, viewportH/768)</c> is applied so the panes keep their aspect on 16:9
/// and 21:9 instead of stretching: side insets stay 9 px scaled from the screen edge, the top edge
/// stays at 303/768 of the screen height, and the pane is 172x330 design pixels scaled by the same
/// factor. At 1920x1080 that is 242x464 at x=13; at 2560x1440 it is 322x619 at x=17.</para>
///
/// <para><b>Layers.</b> The pane layer is <see cref="HudLayer"/> (8), below the V5 corner gauge
/// (<c>VehicleInfoCard</c> layer 9), the game HUD (layer 10) and the pause/result/high-score overlays
/// (130/140/150), so a mirror can never cover them. The whole HUD is hidden and the render targets are
/// switched to <see cref="SubViewport.UpdateMode.Disabled"/> while the tree is paused (pause menu) or
/// while <see cref="Suppressed"/> is set by the owning scene (mission result / high-score screens).</para>
///
/// <para><b>Cost.</b> Each pane renders at exactly its on-screen pixel size (1920x1080: 242x464 =
/// 0.11 MP per side, 0.22 MP total, ~11% of a 1080p frame). Only <c>Always</c> while visible; hidden
/// panes cost no render at all.</para>
/// </summary>
public partial class VehicleMirrorRig : Node3D {
    /// <summary>Console cvar that owns visibility (default 1). Console: <c>uset g_show_mirrors 0</c>.</summary>
    public const string CvarName = "g_show_mirrors";

    /// <summary>Key that toggles the mirror HUD (also rebindable through the console controls).</summary>
    public const Key ToggleKey = Key.F9;

    /// <summary>Input action bound to <see cref="ToggleKey"/> in <c>project.godot</c>.</summary>
    public const string ToggleAction = "mirror_toggle";

    /// <summary>Canvas layer of the mirror PIP; below the V5 gauge (9), HUD (10) and overlays (130+).</summary>
    public const int HudLayer = 8;

    /// <summary>
    /// Cost ladder (M2-23 acceptance: ≤1 ms/frame at 1080p). Measured on this machine the two 1:1
    /// panes cost ≈1.39–1.41 ms mean and the half-resolution step still 1.26–1.30 ms (the cost is
    /// dominated by the two extra scene passes, not by pixels), so the shipped default is
    /// <see cref="MirrorQuality.Alternate"/> (one pane per frame, 30 Hz each, ≈0.65–0.71 ms). The next
    /// step down is <see cref="MirrorQuality.Off"/>.
    /// </summary>
    public enum MirrorQuality {
        /// <summary>Both panes render at 1:1 pane pixels every frame (most expensive: ≈1.4 ms).</summary>
        Full = 0,

        /// <summary>Both panes render every frame at half pane resolution (≈1.28 ms; kept for A/B).</summary>
        HalfRes = 1,

        /// <summary>One pane per frame at full resolution; each side updates at 30 Hz (default).</summary>
        Alternate = 2,

        /// <summary>Mirrors always hidden; no mirror render at all.</summary>
        Off = 3,
    }

    /// <summary>Current degradation step. <see cref="MirrorQuality.Alternate"/> by default.</summary>
    public MirrorQuality Quality = MirrorQuality.Alternate;

    /// <summary>SubViewport pixel scale implied by <see cref="Quality"/>.</summary>
    public float QualityResolutionScale => Quality switch {
        MirrorQuality.Full => 1f,
        MirrorQuality.HalfRes => 0.5f,
        MirrorQuality.Alternate => 1f,
        _ => 0f,
    };

    bool _alternateLeft = true;

    // ---- APPROX: unknown original mirror pose -------------------------------------------------
    /// <summary>Height fraction of the body AABB where the mirror housing sits (APPROX).</summary>
    const float MirrorHeightFraction = 0.62f;

    /// <summary>Lateral distance from the body side (metres) where the camera sits (APPROX).</summary>
    const float MirrorSideMargin = 0.42f;

    /// <summary>How far behind the front face the mirror sits, as a fraction of body length (APPROX).</summary>
    const float MirrorFrontInsetFraction = 0.06f;

    /// <summary>
    /// Outward yaw of each mirror view away from the bus (degrees, APPROX). A real side mirror shows
    /// the lane behind-outboard with the bus side along the inner edge; pointing straight back (or
    /// inward) fills the pane with the bus glass.
    /// </summary>
    const float MirrorOutwardYawDegrees = 16f;

    /// <summary>Downward pitch of the mirror view (degrees, APPROX).</summary>
    const float MirrorDownPitchDegrees = 8f;

    /// <summary>Vertical field of view of a mirror camera (degrees, APPROX).</summary>
    const float MirrorFov = 55f;

    // ---- original ghud.sii geometry, 1024x768 design size -------------------------------------
    const float DesignWidth = 1024f;
    const float DesignHeight = 768f;
    const float PaneLeft = 9f;
    const float PaneRight = 843f;
    // M2-23 PIP layout fix (approved 2026-11-29): the original ghud.sii top is 303, but the project's
    // V5 gauge (top 684 @1080p) and route advisor (top 720) cover the lower part of both panes.
    // Keeping x/width/height/172:330 unchanged, the panes move up so their bottom (486 design) clears
    // both: 1080p y 219..683, 1440p y 293..911. Only the y anchor differs from ghud (documented).
    const float PaneTop = 156f;
    const float PaneWidth = 172f;
    const float PaneHeight = 330f;

    /// <summary>Vehicle whose mirrors are shown; re-assign it when the scene swaps vehicles.</summary>
    public VehicleController? Target;

    /// <summary>
    /// Scene-side suspension (mission result / high-score screen). While true the panes are hidden and
    /// their render targets disabled; the pause menu is handled automatically through the tree pause.
    /// </summary>
    public bool Suppressed;

    /// <summary>Per-rig switch, combined with the cvar (tests and cutscenes use it).</summary>
    public bool Enabled = true;

    /// <summary>
    /// APPROX: <c>ghud.sii</c> only says <c>mirror: true</c>; the original flip rule is not
    /// recovered. This port flips the rendered image horizontally so the pane reads like a real
    /// rear-view mirror (a rear-facing camera without the flip reads like a reversed camera feed).
    /// </summary>
    public bool FlipHorizontal = true;

    /// <summary>
    /// Per-side visibility after the gating rules (F9 override &gt; indicator/hazard &gt; off).
    /// Hidden sides keep their SubViewport at <c>UpdateMode.Disabled</c>.
    /// </summary>
    public bool LeftVisible { get; private set; }
    public bool RightVisible { get; private set; }

    /// <summary>
    /// True when <c>BUSDRIVER_MIRROR_LEGACY_ENV=1</c> reused the shared world environment (A/B
    /// baseline for the perf probe); the shipped path gives each mirror camera its own slim
    /// <see cref="Environment"/>.
    /// </summary>
    public bool LegacyEnvironment => _legacyEnvironment;

    bool _legacyEnvironment;
    Godot.Environment? _mirrorEnvironment;

    /// <summary>True when the panes are visible and rendering this frame.</summary>
    public bool Showing { get; private set; }

    /// <summary>HUD layer holding both panes.</summary>
    public CanvasLayer Hud { get; private set; } = null!;

    public SubViewport LeftViewport { get; private set; } = null!;
    public SubViewport RightViewport { get; private set; } = null!;
    public Camera3D LeftCamera { get; private set; } = null!;
    public Camera3D RightCamera { get; private set; } = null!;
    public Control LeftPane { get; private set; } = null!;
    public Control RightPane { get; private set; } = null!;
    public TextureRect LeftTexture { get; private set; } = null!;
    public TextureRect RightTexture { get; private set; } = null!;

    /// <summary>Vehicle-local X of the left (driver-side, physical +X) and right mirror cameras.</summary>
    public Vector3 LeftCameraLocalPosition { get; private set; }
    public Vector3 RightCameraLocalPosition { get; private set; }

    /// <summary>Half the body width used for the lateral offset (0 when no bounds were available).</summary>
    public float BodyHalfWidth { get; private set; }

    Vector2I _lastViewportSize = new(-1, -1);
    ConsoleCvarStore? _store;
    bool _cvarSubscribed;
    // F9 override, persisted in g_show_mirrors. Default off (2026-11-29): mirrors appear only when
    // the stalk is active or the player turns the override on.
    bool _cvarVisible;

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;

        _legacyEnvironment =
            System.Environment.GetEnvironmentVariable("BUSDRIVER_MIRROR_LEGACY_ENV") == "1";
        if (!_legacyEnvironment) {
            _mirrorEnvironment = CreateMirrorEnvironment();
        }

        BuildHud();
        TrySubscribeCvar();
        SyncFromCvar();
        UpdatePose();
        ApplyState();
        GD.Print($"[mirror] ready visible={Showing} override={_cvarVisible} " +
                 $"cvar={_store?.GetInt(CvarName) ?? -1} sessionOnly={_store?.Find(CvarName)?.Saved == false} " +
                 $"modes={LeftViewport.RenderTargetUpdateMode}/{RightViewport.RenderTargetUpdateMode}");
    }

    public override void _ExitTree() {
        if (_cvarSubscribed && _store != null) {
            _store.Changed -= OnCvarChanged;
        }
        _cvarSubscribed = false;
        _store = null;
    }

    public override void _Process(double delta) {
        TrySubscribeCvar();
        UpdatePaneLayout();
        UpdatePose();
        ApplyState();
    }

    /// <summary>
    /// F9 shortcut: toggles the session-only override. It deliberately does NOT write
    /// <see cref="CvarName"/> — F9 is not a persisted preference, and writing it used to leave
    /// <c>uset g_show_mirrors "1"</c> in config.cfg so the mirrors came back on every launch.
    /// </summary>
    /// <returns>True when the mirrors are now visible.</returns>
    public bool ToggleVisible() {
        _cvarVisible = !_cvarVisible;
        ApplyState();
        return _cvarVisible;
    }

    /// <summary>Direct visibility override that does not touch the cvar (tests / cutscenes).</summary>
    public void SetVisibleWanted(bool visible) => _cvarVisible = visible;

    // ---------------------------------------------------------------------------------------------
    // Mirror-only environment (2026-11-29): a shared-world SubViewport otherwise re-runs the main
    // WorldEnvironment's SDFGI/SSAO/SSIL/SSR/glow/volumetric fog/DOF in each 241x464 pane, which was
    // the main cause of the stutter. Each mirror camera gets this slim Environment instead; the main
    // viewport keeps its own environment untouched. Sky is shared (its radiance is cached) so the
    // mirror still shows the same sky; reflections and all screen-space effects are off.
    // ---------------------------------------------------------------------------------------------

    Godot.Environment CreateMirrorEnvironment() {
        var environment = new Godot.Environment {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.52f, 0.56f, 0.60f),
            AmbientLightEnergy = 0.55f,
            ReflectedLightSource = Godot.Environment.ReflectionSource.Disabled,
            TonemapMode = Godot.Environment.ToneMapper.Filmic,
            GlowEnabled = false,
            FogEnabled = false,
            VolumetricFogEnabled = false,
            SsaoEnabled = false,
            SsilEnabled = false,
            SdfgiEnabled = false,
            SsrEnabled = false,
        };

        Godot.Environment? main = GetViewport()?.FindWorld3D()?.Environment;
        if (main?.Sky != null) {
            environment.Sky = main.Sky;
        } else {
            // No sky in this world (dev scenes): fall back to a flat sky-blue background.
            environment.BackgroundMode = Godot.Environment.BGMode.Color;
            environment.BackgroundColor = new Color(0.58f, 0.66f, 0.76f);
        }

        return environment;
    }

    // ---------------------------------------------------------------------------------------------
    // HUD construction
    // ---------------------------------------------------------------------------------------------

    void BuildHud() {
        Hud = new CanvasLayer { Name = "MirrorHud", Layer = HudLayer, Visible = false };
        AddChild(Hud);

        var root = new Control {
            Name = "MirrorRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        Hud.AddChild(root);

        (LeftPane, LeftViewport, LeftCamera, LeftTexture) = BuildPane(root, "MirrorLeft");
        (RightPane, RightViewport, RightCamera, RightTexture) = BuildPane(root, "MirrorRight");

        UpdatePaneLayout(force: true);
        LeftTexture.Texture = LeftViewport.GetTexture();
        RightTexture.Texture = RightViewport.GetTexture();
    }

    (Control Pane, SubViewport Viewport, Camera3D Camera, TextureRect Texture) BuildPane(Control root, string name) {
        var pane = new Control { Name = name, MouseFilter = Control.MouseFilterEnum.Ignore };

        var viewport = new SubViewport {
            Name = "MirrorViewport",
            Size = new Vector2I((int)PaneWidth, (int)PaneHeight),
            OwnWorld3D = false,
            TransparentBg = false,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,
            HandleInputLocally = false,
            ProcessMode = ProcessModeEnum.Always,
        };
        AddChild(viewport);

        var camera = new Camera3D {
            Name = "MirrorCamera",
            Fov = MirrorFov,
            Near = 0.05f,
            // A mirror never needs the whole 2 km draw distance; 300 m keeps the far vegetation and
            // skyline out of the two extra passes without visibly shortening the rear view.
            Far = 300f,
            KeepAspect = Camera3D.KeepAspectEnum.Height,
            Current = true,
        };
        if (!_legacyEnvironment && _mirrorEnvironment != null) {
            camera.Environment = _mirrorEnvironment;
        }
        viewport.AddChild(camera);

        var texture = new TextureRect {
            Name = "MirrorView",
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            FlipH = FlipHorizontal,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        texture.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        pane.AddChild(texture);

        var frame = new MirrorFrame { Name = "MirrorFrame", MouseFilter = Control.MouseFilterEnum.Ignore };
        frame.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        pane.AddChild(frame);

        root.AddChild(pane);
        return (pane, viewport, camera, texture);
    }

    // ---------------------------------------------------------------------------------------------
    // Layout (ghud.sii proportions, uniform scale so 16:9 / 21:9 keep the pane aspect)
    // ---------------------------------------------------------------------------------------------

    void UpdatePaneLayout(bool force = false) {
        Vector2 view = GetViewport().GetVisibleRect().Size;
        // Headless runs (VehicleSystemsTest) report a tiny window; fall back to the project design
        // resolution so the layout stays the same as a real 1920x1080 window.
        if (view.X < 640f || view.Y < 360f) {
            view = new Vector2(
                ProjectSettings.GetSetting("display/window/size/viewport_width", 1920f).AsSingle(),
                ProjectSettings.GetSetting("display/window/size/viewport_height", 1080f).AsSingle());
        }
        var size = new Vector2I(Mathf.Max((int)view.X, 1), Mathf.Max((int)view.Y, 1));
        if (!force && size == _lastViewportSize) {
            return;
        }
        _lastViewportSize = size;

        // One uniform design scale: 1024x768 maps 1:1; wider screens grow by height only, so the
        // pane keeps the 172:330 aspect and stays clear of the centre HUD.
        float scale = Mathf.Min(size.X / DesignWidth, size.Y / DesignHeight);
        float w = PaneWidth * scale;
        float h = PaneHeight * scale;
        float top = PaneTop * scale;
        float left = PaneLeft * scale;
        float right = size.X - (PaneLeft + PaneWidth) * scale;

        ApplyPaneRect(LeftPane, new Rect2(left, top, w, h), size);
        ApplyPaneRect(RightPane, new Rect2(right, top, w, h), size);
    }

    static void ApplyPaneRect(Control pane, Rect2 rect, Vector2I viewportSize) {
        // Re-anchor to the top-left corner so Position/Size are absolute pixels.
        pane.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        pane.Position = rect.Position;
        pane.Size = rect.Size;
        pane.Visible = rect.Size.X >= 1f && rect.Size.Y >= 1f;
    }

    void ResizeViewport(SubViewport viewport, Control pane) {
        float scale = Mathf.Max(QualityResolutionScale, 0f);
        var target = new Vector2I(
            Mathf.Max((int)(pane.Size.X * scale), 1),
            Mathf.Max((int)(pane.Size.Y * scale), 1));
        if (viewport.Size != target) {
            viewport.Size = target;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Camera pose (body AABB based, never a hard-coded width)
    // ---------------------------------------------------------------------------------------------

    void UpdatePose() {
        if (Target == null || !GodotObject.IsInstanceValid(Target)) {
            return;
        }

        if (!VehicleCameraBounds.TryGetLocalBounds(Target, out Aabb bounds)) {
            // Fallback for vehicles without a collider/bounds: a typical 12 m city bus.
            bounds = new Aabb(new Vector3(-1.275f, 0.2f, -6f), new Vector3(2.55f, 3.0f, 12f));
        }

        BodyHalfWidth = bounds.Size.X * 0.5f;
        float centerX = bounds.Position.X + BodyHalfWidth;
        float side = BodyHalfWidth + MirrorSideMargin;
        float y = bounds.Position.Y + bounds.Size.Y * MirrorHeightFraction;
        float z = bounds.End.Z - Mathf.Max(bounds.Size.Z * MirrorFrontInsetFraction, 0.4f);

        LeftCameraLocalPosition = new Vector3(centerX + side, y, z);
        RightCameraLocalPosition = new Vector3(centerX - side, y, z);

        // Vehicle local frame: +Z forward, -X right. The left mirror looks back and slightly
        // outboard (+X): positive yaw takes -Z towards -X, so the left camera needs a negative yaw;
        // the right one is mirrored. Both tilt down.
        Transform3D vehicle = Target.GlobalTransform;
        LeftCamera.GlobalTransform = vehicle * new Transform3D(
            Basis.FromEuler(new Vector3(
                Mathf.DegToRad(-MirrorDownPitchDegrees),
                Mathf.DegToRad(-MirrorOutwardYawDegrees),
                0f)),
            LeftCameraLocalPosition);
        RightCamera.GlobalTransform = vehicle * new Transform3D(
            Basis.FromEuler(new Vector3(
                Mathf.DegToRad(-MirrorDownPitchDegrees),
                Mathf.DegToRad(MirrorOutwardYawDegrees),
                0f)),
            RightCameraLocalPosition);

        ResizeViewport(LeftViewport, LeftPane);
        ResizeViewport(RightViewport, RightPane);
    }

    // ---------------------------------------------------------------------------------------------
    // Visibility / render gating
    // ---------------------------------------------------------------------------------------------

    void ApplyState() {
        bool paused = GetTree()?.Paused ?? false;
        bool gated = Enabled && !Suppressed && !paused && Quality != MirrorQuality.Off;
        bool panesFit = LeftPane.Size.X >= 1f && LeftPane.Size.Y >= 1f
                        && RightPane.Size.X >= 1f && RightPane.Size.Y >= 1f;

        // Visibility priority (2026-11-29): F9 override > turn signal / hazard > off.
        //   F9 on            -> both sides always;
        //   hazard           -> both sides;
        //   indicator left   -> left only, indicator right -> right only;
        //   otherwise        -> hidden (zero render cost).
        bool overrideOn = _cvarVisible;
        VehicleLightSystem? lights = Target?.Lights;
        bool hazard = lights?.Hazard ?? false;
        bool leftSignal = lights?.IndicatorLeft ?? false;
        bool rightSignal = lights?.IndicatorRight ?? false;

        LeftVisible = gated && panesFit && (overrideOn || hazard || leftSignal);
        RightVisible = gated && panesFit && (overrideOn || hazard || rightSignal);
        Showing = LeftVisible || RightVisible;
        Hud.Visible = Showing;
        LeftPane.Visible = LeftVisible;
        RightPane.Visible = RightVisible;

        if (!LeftVisible) {
            SetUpdateMode(LeftViewport, SubViewport.UpdateMode.Disabled);
        }
        if (!RightVisible) {
            SetUpdateMode(RightViewport, SubViewport.UpdateMode.Disabled);
        }

        if (LeftVisible && RightVisible) {
            if (Quality == MirrorQuality.Alternate) {
                // Both sides visible: keep the cost ladder's alternating step (30 Hz per side).
                _alternateLeft = !_alternateLeft;
                SetUpdateMode(LeftViewport,
                    _alternateLeft ? SubViewport.UpdateMode.Always : SubViewport.UpdateMode.Disabled);
                SetUpdateMode(RightViewport,
                    _alternateLeft ? SubViewport.UpdateMode.Disabled : SubViewport.UpdateMode.Always);
            } else {
                SetUpdateMode(LeftViewport, SubViewport.UpdateMode.Always);
                SetUpdateMode(RightViewport, SubViewport.UpdateMode.Always);
            }
            return;
        }

        // A single visible side renders every frame (no point alternating with itself).
        if (LeftVisible) {
            SetUpdateMode(LeftViewport, SubViewport.UpdateMode.Always);
        }
        if (RightVisible) {
            SetUpdateMode(RightViewport, SubViewport.UpdateMode.Always);
        }
    }

    static void SetUpdateMode(SubViewport viewport, SubViewport.UpdateMode mode) {
        if (viewport.RenderTargetUpdateMode != mode) {
            viewport.RenderTargetUpdateMode = mode;
        }
    }

    public override void _UnhandledInput(InputEvent @event) {
        if (@event.IsActionPressed(ToggleAction) || @event.IsActionPressed("mirror_toggle")) {
            if (ConsoleInputLock.Active || DebugConsole.Instance?.IsOpen == true) {
                return;
            }
            ToggleVisible();
        }
    }

    // ---------------------------------------------------------------------------------------------
    // cvar bridge (same pattern as RouteMapOverlay / g_show_map)
    // ---------------------------------------------------------------------------------------------

    void TrySubscribeCvar() {
        if (_cvarSubscribed) {
            return;
        }
        ConsoleCvarStore? store = TryGetCvarStore();
        if (store == null) {
            return;
        }
        _store = store;
        store.Changed += OnCvarChanged;
        _cvarSubscribed = true;
        SyncFromCvar();
    }

    static ConsoleCvarStore? TryGetCvarStore() {
        try {
            DebugConsole? console = DebugConsole.Instance;
            if (console == null || !GodotObject.IsInstanceValid(console)) {
                return null;
            }
            return console.Session?.Cvars;
        } catch (Exception) {
            return null;
        }
    }

    void SyncFromCvar() {
        _cvarVisible = (_store?.GetInt(CvarName) ?? 0) != 0;
        ApplyState();
    }

    void OnCvarChanged(ConsoleCvar cvar) {
        if (!string.Equals(cvar.Name, CvarName, StringComparison.Ordinal)) {
            return;
        }
        _cvarVisible = cvar.AsInt() != 0;
        ApplyState();
    }
}

/// <summary>Thin frame drawn over a mirror pane (approx. of the original 10 px <c>frame_common</c>).</summary>
public partial class MirrorFrame : Control {
    public override void _Draw() {
        Vector2 size = Size;
        if (size.X < 2f || size.Y < 2f) {
            return;
        }
        Color line = new(0.82f, 0.86f, 0.90f, 0.55f);
        Color shade = new(0.02f, 0.03f, 0.04f, 0.25f);
        DrawRect(new Rect2(Vector2.Zero, size), shade, false, 1f);
        DrawRect(new Rect2(0f, 0f, size.X, 2f), line);
        DrawRect(new Rect2(0f, size.Y - 2f, size.X, 2f), line);
        DrawRect(new Rect2(0f, 0f, 2f, size.Y), line);
        DrawRect(new Rect2(size.X - 2f, 0f, 2f, size.Y), line);
    }
}
