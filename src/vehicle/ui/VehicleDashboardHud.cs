using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Modern dashboard overlay for a <see cref="VehicleController"/>: speedometer, tachometer with red
/// zone, gear, air-brake pressure bars, retarder stage, ABS/ASR/ESP/parking/low-air warning lamps and
/// the body-system status (doors, wipers, headlights, indicators).
///
/// <para><b>Usage.</b> Create it in a scene and point it at a vehicle:</para>
/// <code>
/// var dash = new VehicleDashboardHud { Name = "Dashboard", Target = vehicle };
/// AddChild(dash);
/// </code>
/// If <see cref="Target"/> is left unset the HUD acquires the first <see cref="VehicleController"/>
/// it can find in its own scene (parent/siblings), which mirrors how the old debug HUD is wired.
///
/// <para><b>Headless safety.</b> The gauges are drawn with plain <see cref="Control"/> primitives in
/// <see cref="_Draw"/> and the text uses built-in <see cref="Label"/> nodes — no font or texture
/// resources are loaded, so running the driving scenes with <c>--headless</c> (dynamics tests, smoke
/// runs) cannot fail on UI assets. The panel is centered at the bottom of the viewport and scales
/// down on narrow windows.</para>
/// </summary>
public partial class VehicleDashboardHud : CanvasLayer {
    /// <summary>Vehicle whose state is displayed.</summary>
    public VehicleController? Target;

    /// <summary>Latest snapshot; also readable by tests/code.</summary>
    public VehicleDashboardData Data { get; } = new();

    /// <summary>When false the warning-lamp row is hidden (used by cutscenes/cinematics).</summary>
    public bool ShowWarnings = true;

    private const int WarningCount = 8;
    private const float TargetRetrySeconds = 1f;

    private Control _root = null!;
    private Control _panel = null!;
    private VehicleDashboardCanvas _canvas = null!;
    private Label _vehicleName = null!;
    private Label _statusDoors = null!;
    private Label _statusEnv = null!;
    private Label _speedValue = null!;
    private Label _speedUnit = null!;
    private Label _rpmValue = null!;
    private Label _rpmUnit = null!;
    private Label _gearCaption = null!;
    private Label _gearValue = null!;
    private Label _airCaption = null!;
    private Label _airValue = null!;
    private Label _brakeCaption = null!;
    private Label _brakeValue = null!;
    private Label _retCaption = null!;
    private Label _retValue = null!;
    private readonly Label[] _warnings = new Label[WarningCount];

    private bool _built;
    private float _targetRetryTimer;
    private float _panelScale = 1f;

    public override void _Ready() {
        // Draw above the 3D world and above the default debug HUD (layer 1).
        Layer = 10;
        BuildUi();
        _built = true;

        if (!TargetAlive()) {
            TryAcquireTarget();
        }

        Refresh();
        UpdateVisuals();
    }

    public override void _Process(double delta) {
        if (!_built) {
            return;
        }

        if (!TargetAlive()) {
            Target = null;
            _targetRetryTimer -= (float)delta;
            if (_targetRetryTimer <= 0f) {
                _targetRetryTimer = TargetRetrySeconds;
                TryAcquireTarget();
            }
        }

        Refresh();
        UpdateVisuals();
        UpdatePanelScale();
        _canvas.QueueRedraw();
    }

    /// <summary>
    /// Pulls a fresh snapshot from <see cref="Target"/> into <see cref="Data"/> and returns it.
    /// Public so tests/scenes can sample the dashboard without relying on <see cref="_Process"/>.
    /// </summary>
    public VehicleDashboardData Refresh() {
        VehicleController? target = Target;
        if (target == null || !GodotObject.IsInstanceValid(target)) {
            Target = null;
            FillEmpty();
            return Data;
        }

        VehicleController vehicle = target;
        VehiclePreset? preset = vehicle.Preset;

        Data.VehicleName = preset?.DisplayName ?? vehicle.Name;

        // ---- Drivetrain ----
        Data.SpeedKmh = Safe(vehicle.SpeedKmh);
        Data.Reversing = Safe(vehicle.ForwardSpeed) < -0.2f;
        Data.SpeedGaugeMaxKmh = 120f;

        Powertrain? powertrain = vehicle.Powertrain;
        Data.EngineRpm = Safe(powertrain?.EngineRpm ?? 0f);
        EnginePreset? engine = preset?.Engine;
        Data.EngineMaxRpm = Mathf.Max(engine?.MaxRpm ?? 2200f, 100f);
        Data.EngineIdleRpm = Mathf.Clamp(engine?.IdleRpm ?? 600f, 0f, Data.EngineMaxRpm - 100f);
        Data.EngineRedlineRpm = Mathf.Lerp(Data.EngineIdleRpm, Data.EngineMaxRpm, 0.82f);

        int gear = powertrain?.Gear ?? 0;
        Data.Gear = gear;
        Data.GearLabel = gear switch {
            < 0 => "R",
            0 => "N",
            _ => gear.ToString(),
        };
        Data.Clutch = Safe(powertrain?.ClutchEngagement ?? 0f);
        Data.Throttle = Mathf.Clamp(Safe(vehicle.Input.Throttle), 0f, 1f);
        Data.Brake = Mathf.Clamp(Safe(vehicle.Input.Brake), 0f, 1f);
        Data.Steer = Mathf.Clamp(Safe(vehicle.Input.Steer), -1f, 1f);
        Data.Handbrake = vehicle.Input.Handbrake > 0.5f;

        // ---- Brake system / air system ----
        DriverAidState aids = vehicle.Aids;
        BrakeSystemPreset? brakes = preset?.BrakeSystem;
        Data.AirNominalBar = Mathf.Max(brakes?.NominalPressureBar ?? 8f, 0.1f);
        Data.AirMaxServiceBar = Mathf.Max(brakes?.MaxServicePressureBar ?? 7.5f, 0.1f);
        Data.AirWarningBar = brakes?.MinimumWarningPressureBar ?? 4.5f;

        Data.BrakePressureBar = Safe(aids.BrakePressureBar);
        Data.ReservoirPressureBar = Safe(aids.ReservoirPressureBar);
        Data.LowPressureWarning = aids.LowPressureWarning;
        Data.ParkingBrake = aids.ParkingBrakeEngaged || Data.Handbrake;

        // ---- Auxiliary brakes ----
        Data.RetarderLevel = Mathf.Max(aids.RetarderLevel, 0);
        Data.RetarderLevelCount = Mathf.Max(aids.RetarderLevelCount, 1);
        Data.RetarderActive = aids.RetarderActive;
        Data.EngineBrakeActive = aids.EngineBrakeActive;

        // ---- Driving aids ----
        Data.AbsActive = aids.AbsActive;
        Data.AbsActivity = Safe(aids.AbsActivity);
        Data.AbsWheelCount = aids.AbsWheelCount;
        Data.TractionControlActive = aids.TractionControlActive;
        Data.TractionCutFraction = Safe(aids.TractionCutFraction);
        Data.StabilityControlActive = aids.StabilityControlActive;

        // ---- Doors ----
        VehicleDoorSystem? doors = vehicle.Doors;
        if (doors != null) {
            Data.Doors = doors.State;
            Data.DoorStatus = doors.StatusLine;
            Data.DoorOpenFraction = Mathf.Clamp(Safe(doors.OpenFraction), 0f, 1f);
            Data.DoorCanOpen = doors.CanOpen;
            Data.DoorCanDriveAway = doors.CanDriveAway;
            Data.DoorInterlockHint = doors.LastDeniedReason;
        }

        // ---- Wipers ----
        WiperSystem? wipers = vehicle.Wipers;
        if (wipers != null) {
            Data.Wipers = wipers.Mode;
            Data.WiperStatus = wipers.StatusLine;
            Data.WipersActive = wipers.IsWiping;
            Data.WiperSpeedFactor = Safe(wipers.SpeedFactor);
        }

        // ---- Lights / indicators ----
        VehicleLightSystem? lights = vehicle.Lights;
        if (lights != null) {
            Data.Headlights = lights.Mode;
            Data.HeadlightStatus = lights.StatusLine;
            Data.IndicatorLeft = lights.IndicatorLeft;
            Data.IndicatorRight = lights.IndicatorRight;
            Data.Hazard = lights.Hazard;
            Data.BrakeLightOn = lights.BrakeLightOn;
            Data.IndicatorPhase = Mathf.Clamp(Safe(lights.IndicatorPhase), 0f, 1f);
            Data.IndicatorBlinkOn = lights.BlinkOn;
            Data.ReverseLightsOn = lights.ReverseLightsOn;
        }

        return Data;
    }

    /// <summary>Clears the snapshot (no vehicle).</summary>
    private void FillEmpty() {
        Data.VehicleName = "";
        Data.SpeedKmh = 0f;
        Data.Reversing = false;
        Data.EngineRpm = 0f;
        Data.Gear = 0;
        Data.GearLabel = "N";
        Data.Clutch = 0f;
        Data.Throttle = 0f;
        Data.Brake = 0f;
        Data.Steer = 0f;
        Data.Handbrake = false;
        Data.BrakePressureBar = 0f;
        Data.ReservoirPressureBar = 0f;
        Data.LowPressureWarning = false;
        Data.ParkingBrake = false;
        Data.RetarderLevel = 0;
        Data.RetarderActive = false;
        Data.EngineBrakeActive = false;
        Data.AbsActive = false;
        Data.AbsActivity = 0f;
        Data.AbsWheelCount = 0;
        Data.TractionControlActive = false;
        Data.TractionCutFraction = 0f;
        Data.StabilityControlActive = false;
        Data.Doors = DoorState.Closed;
        Data.DoorStatus = "Closed";
        Data.DoorOpenFraction = 0f;
        Data.DoorCanOpen = false;
        Data.DoorCanDriveAway = true;
        Data.DoorInterlockHint = "";
        Data.Wipers = WiperMode.Off;
        Data.WiperStatus = "Off";
        Data.WipersActive = false;
        Data.WiperSpeedFactor = 0f;
        Data.Headlights = HeadlightMode.Off;
        Data.HeadlightStatus = "Off";
        Data.IndicatorLeft = false;
        Data.IndicatorRight = false;
        Data.Hazard = false;
        Data.BrakeLightOn = false;
        Data.IndicatorPhase = 0f;
        Data.IndicatorBlinkOn = false;
        Data.ReverseLightsOn = false;
    }

    // ---- target resolution --------------------------------------------------------------------

    private bool TargetAlive() => Target != null && GodotObject.IsInstanceValid(Target);

    /// <summary>
    /// Finds the vehicle when none was assigned: a direct vehicle parent, then the nearest
    /// <see cref="VehicleController"/> in the sibling subtree, then the whole scene.
    /// </summary>
    private void TryAcquireTarget() {
        if (TargetAlive()) {
            return;
        }

        Target = null;
        Node? parent = GetParent();
        if (parent is VehicleController direct) {
            Target = direct;
            return;
        }

        if (parent != null) {
            VehicleController? found = FindVehicle(parent, 0);
            if (found != null) {
                Target = found;
                return;
            }
        }

        Node? root = GetTree()?.Root;
        if (root != null) {
            Target = FindVehicle(root, 0);
        }
    }

    private static VehicleController? FindVehicle(Node node, int depth) {
        if (depth > 8) {
            return null;
        }

        foreach (Node child in node.GetChildren()) {
            if (child is VehicleController vehicle) {
                return vehicle;
            }

            VehicleController? nested = FindVehicle(child, depth + 1);
            if (nested != null) {
                return nested;
            }
        }

        return null;
    }

    // ---- UI construction ----------------------------------------------------------------------

    private void BuildUi() {
        _root = new Control {
            Name = "DashboardRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _root.AnchorRight = 1f;
        _root.AnchorBottom = 1f;
        _root.OffsetRight = 0f;
        _root.OffsetBottom = 0f;
        AddChild(_root);

        _panel = new Control {
            Name = "Panel",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _panel.AnchorLeft = 0.5f;
        _panel.AnchorRight = 0.5f;
        _panel.AnchorTop = 1f;
        _panel.AnchorBottom = 1f;
        _panel.OffsetLeft = -DashboardLayout.PanelWidth * 0.5f;
        _panel.OffsetRight = DashboardLayout.PanelWidth * 0.5f;
        _panel.OffsetTop = -DashboardLayout.PanelHeight - DashboardLayout.BottomMargin;
        _panel.OffsetBottom = -DashboardLayout.BottomMargin;
        _root.AddChild(_panel);

        _canvas = new VehicleDashboardCanvas {
            Name = "Gauges",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Data = Data,
        };
        _canvas.AnchorRight = 1f;
        _canvas.AnchorBottom = 1f;
        _canvas.OffsetRight = 0f;
        _canvas.OffsetBottom = 0f;
        _panel.AddChild(_canvas);

        var nameColor = new Color(0.72f, 0.8f, 0.92f);
        var dimColor = new Color(0.58f, 0.64f, 0.74f);
        var valueColor = new Color(0.95f, 0.97f, 1f);
        var rpmColor = new Color(1f, 0.68f, 0.3f);
        var accent = new Color(0.45f, 0.85f, 1f);

        _vehicleName = MakeLabel(_panel, new Vector2(22f, 6f), new Vector2(320f, 18f),
            "", 14, nameColor);
        _statusDoors = MakeLabel(_panel, new Vector2(22f, 26f), new Vector2(280f, 16f),
            "", 11, dimColor);
        _statusEnv = MakeLabel(_panel, new Vector2(DashboardLayout.PanelWidth - 302f, 26f),
            new Vector2(280f, 16f), "", 11, dimColor, HorizontalAlignment.Right);

        // Gear block in the middle column.
        _gearCaption = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 60f, 20f),
            new Vector2(120f, 14f), "GEAR", 10, dimColor, HorizontalAlignment.Center);
        _gearValue = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 60f, 34f),
            new Vector2(120f, 52f), "N", 44, valueColor, HorizontalAlignment.Center);

        // Speed / RPM digital readouts (inside the gauges).
        _speedValue = MakeLabel(_panel, new Vector2(90f, 174f), new Vector2(120f, 34f),
            "0", 30, valueColor, HorizontalAlignment.Center);
        _speedUnit = MakeLabel(_panel, new Vector2(90f, 208f), new Vector2(120f, 16f),
            "km/h", 11, dimColor, HorizontalAlignment.Center);
        _rpmValue = MakeLabel(_panel, new Vector2(DashboardLayout.PanelWidth - 210f, 174f),
            new Vector2(120f, 34f), "0", 26, rpmColor, HorizontalAlignment.Center);
        _rpmUnit = MakeLabel(_panel, new Vector2(DashboardLayout.PanelWidth - 210f, 208f),
            new Vector2(120f, 16f), "rpm", 11, dimColor, HorizontalAlignment.Center);

        // Warning lamps: 4 x 2 grid under the gear.
        string[] warningTexts = { "ABS", "ASR", "ESP", "PARK", "LOW AIR", "DOORS", "RETARDER", "ENG BRK" };
        for (int i = 0; i < WarningCount; i++) {
            int column = i % 4;
            int row = i / 4;
            var label = MakeLabel(_panel,
                new Vector2(DashboardLayout.WarningX + column * DashboardLayout.WarningStep, 104f + row * 22f),
                new Vector2(DashboardLayout.WarningStep - 4f, 18f),
                warningTexts[i], 9, WarningColor(i), HorizontalAlignment.Center);
            label.Visible = false;
            _warnings[i] = label;
        }

        // Air-brake pressure bars + retarder stage.
        _airCaption = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 138f, 158f), new Vector2(36f, 18f),
            "AIR", 10, dimColor);
        _airValue = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX + 72f, 158f), new Vector2(76f, 18f),
            "--", 10, accent, HorizontalAlignment.Right);
        _brakeCaption = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 138f, 182f), new Vector2(36f, 18f),
            "BRK", 10, dimColor);
        _brakeValue = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX + 72f, 182f), new Vector2(76f, 18f),
            "--", 10, accent, HorizontalAlignment.Right);
        _retCaption = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 138f, 206f), new Vector2(36f, 18f),
            "RET", 10, dimColor);
        _retValue = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX + 72f, 206f), new Vector2(76f, 18f),
            "0/3", 10, accent, HorizontalAlignment.Right);
    }

    private static Label MakeLabel(
        Control parent,
        Vector2 position,
        Vector2 size,
        string text,
        int fontSize,
        Color color,
        HorizontalAlignment alignment = HorizontalAlignment.Left) {
        var label = new Label {
            Text = text,
            Position = position,
            Size = size,
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
        label.AddThemeConstantOverride("outline_size", Mathf.Max(2, fontSize / 6));
        parent.AddChild(label);
        return label;
    }

    private static Color WarningColor(int index) => index switch {
        3 => new Color(1f, 0.35f, 0.3f),      // PARK
        4 => new Color(1f, 0.35f, 0.3f),      // LOW AIR
        5 => new Color(1f, 0.55f, 0.25f),     // DOORS
        <= 2 => new Color(1f, 0.75f, 0.2f),   // ABS / ASR / ESP
        _ => new Color(0.4f, 0.9f, 0.95f),    // RETARDER / ENG BRK
    };

    private void UpdatePanelScale() {
        Vector2 viewportSize = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1280f, 720f);
        float scale = viewportSize.X <= 1f ? 1f : Mathf.Clamp(viewportSize.X / 1280f, 0.72f, 1.15f);
        if (Mathf.IsEqualApprox(scale, _panelScale)) {
            return;
        }

        _panelScale = scale;
        _panel.PivotOffset = new Vector2(DashboardLayout.PanelWidth * 0.5f, DashboardLayout.PanelHeight);
        _panel.Scale = new Vector2(scale, scale);
    }

    // ---- per-frame visual update --------------------------------------------------------------

    private void UpdateVisuals() {
        bool alive = TargetAlive();

        SetText(_vehicleName, alive ? Data.VehicleName : "NO VEHICLE");

        // Body-system status line.
        string doorState = Data.DoorStatus.ToUpperInvariant();
        SetText(_statusDoors, $"DOORS: {doorState}");
        _statusDoors.AddThemeColorOverride("font_color", Data.DoorsClosed
            ? new Color(0.55f, 0.78f, 0.62f)
            : new Color(1f, 0.72f, 0.28f));

        string indicatorState = Data.Hazard ? "HAZARD"
            : Data.IndicatorLeft ? "LEFT"
            : Data.IndicatorRight ? "RIGHT"
            : "";
        string env = $"WIPERS: {ShortWiper(Data.Wipers)}   LIGHTS: {ShortLights(Data.Headlights)}";
        if (indicatorState.Length > 0) {
            env += $"   {indicatorState}";
        }
        SetText(_statusEnv, env);

        // Gear.
        SetText(_gearValue, Data.GearLabel);
        _gearValue.AddThemeColorOverride("font_color", Data.Gear switch {
            < 0 => new Color(1f, 0.4f, 0.35f),
            0 => new Color(0.72f, 0.78f, 0.86f),
            _ => new Color(0.95f, 0.97f, 1f),
        });

        // Digital readouts.
        SetText(_speedValue, Mathf.RoundToInt(Data.SpeedKmh).ToString());
        SetText(_rpmValue, Mathf.RoundToInt(Data.EngineRpm).ToString());

        // Warning lamps.
        SetWarning(0, Data.AbsActive);
        SetWarning(1, Data.TractionControlActive);
        SetWarning(2, Data.StabilityControlActive);
        SetWarning(3, Data.ParkingBrake);
        SetWarning(4, Data.LowPressureWarning);
        SetWarning(5, !Data.DoorsClosed);
        SetWarning(6, Data.RetarderActive || Data.RetarderLevel > 0);
        SetWarning(7, Data.EngineBrakeActive);

        // Air-brake / retarder readouts.
        SetText(_airValue, Data.ReservoirPressureBar > 0.01f
            ? $"{Data.ReservoirPressureBar:0.0} bar"
            : "--");
        SetText(_brakeValue, Data.BrakePressureBar > 0.01f
            ? $"{Data.BrakePressureBar:0.0} bar"
            : Data.Brake > 0.01f ? $"{Data.Brake * 100f:0}%" : "--");
        SetText(_retValue, $"{Data.RetarderLevel}/{Mathf.Max(Data.RetarderLevelCount, 1)}");
    }

    private void SetWarning(int index, bool on) {
        Label? label = _warnings[index];
        if (label == null) {
            return;
        }

        bool visible = on && ShowWarnings;
        if (label.Visible != visible) {
            label.Visible = visible;
        }
    }

    private static void SetText(Label label, string text) {
        if (label == null || label.Text == text) {
            return;
        }

        label.Text = text;
    }

    private static string ShortWiper(WiperMode mode) => mode switch {
        WiperMode.Off => "OFF",
        WiperMode.Intermittent => "INT",
        WiperMode.Slow => "SLOW",
        _ => "FAST",
    };

    private static string ShortLights(HeadlightMode mode) => mode switch {
        HeadlightMode.Off => "OFF",
        HeadlightMode.LowBeam => "LOW",
        _ => "HIGH",
    };

    /// <summary>Replaces NaN/inf telemetry (a physics solver blow-up) with a safe value.</summary>
    private static float Safe(float value) => float.IsFinite(value) ? value : 0f;
}

/// <summary>Fixed pixel layout shared by the HUD labels and the custom-drawn gauge canvas.</summary>
internal static class DashboardLayout {
    public const float PanelWidth = 880f;
    public const float PanelHeight = 270f;
    public const float BottomMargin = 18f;

    public const float CenterX = PanelWidth * 0.5f;

    public static readonly Vector2 SpeedCenter = new(150f, 150f);
    public static readonly Vector2 RpmCenter = new(PanelWidth - 150f, 150f);
    public const float GaugeRadius = 100f;

    /// <summary>Gauge arc start angle (screen degrees, 0 = +X, clockwise) and total sweep.</summary>
    public const float GaugeStartDegrees = 145f;

    public const float GaugeSweepDegrees = 250f;

    /// <summary>Warning-lamp grid origin and column pitch (4 x 2).</summary>
    public const float WarningX = CenterX - 138f;

    public const float WarningStep = 68f;

    public static readonly Vector2 LeftArrowCenter = new(42f, 74f);
    public static readonly Vector2 RightArrowCenter = new(PanelWidth - 42f, 74f);

    public static readonly Vector2 AirCaptionPosition = new(CenterX - 138f, 158f);
    public static readonly Vector2 AirBarPosition = new(CenterX - 102f, 164f);
    public static readonly Vector2 BrakeBarPosition = new(CenterX - 102f, 188f);
    public static readonly Vector2 RetarderBarPosition = new(CenterX - 102f, 210f);
    public const float BarWidth = 172f;
    public const float BarHeight = 8f;
}

/// <summary>
/// Custom-drawn part of the dashboard: panel background, both gauge dials with ticks/needles, the
/// air-pressure bars, retarder segments and the turn-indicator arrows. All drawing uses
/// <see cref="Control"/> primitives so nothing depends on imported assets (headless-safe).
/// </summary>
internal partial class VehicleDashboardCanvas : Control {
    /// <summary>Snapshot to render (owned by the HUD and refreshed every frame).</summary>
    public VehicleDashboardData Data = null!;

    private StyleBoxFlat? _panelStyle;

    private static readonly Color SpeedAccent = new(0.36f, 0.83f, 1f);
    private static readonly Color RpmAccent = new(1f, 0.62f, 0.25f);
    private static readonly Color RedlineColor = new(1f, 0.28f, 0.24f, 0.75f);
    private static readonly Color TrackColor = new(1f, 1f, 1f, 0.10f);
    private static readonly Color TickColor = new(1f, 1f, 1f, 0.45f);
    private static readonly Color DimTickColor = new(1f, 1f, 1f, 0.18f);
    private static readonly Color IndicatorLitColor = new(1f, 0.66f, 0.12f, 0.98f);
    private static readonly Color IndicatorDimColor = new(1f, 1f, 1f, 0.13f);
    private static readonly Color RetarderColor = new(0.4f, 0.88f, 0.95f);
    private static readonly Color RetarderIdleColor = new(1f, 1f, 1f, 0.12f);
    private static readonly Color ReservoirColor = new(0.45f, 0.85f, 1f);
    private static readonly Color BrakeBarColor = new(1f, 0.45f, 0.35f);

    public override void _Ready() {
        _panelStyle = new StyleBoxFlat {
            BgColor = new Color(0.045f, 0.055f, 0.075f, 0.88f),
            BorderColor = new Color(1f, 1f, 1f, 0.08f),
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            CornerRadiusTopLeft = 20,
            CornerRadiusTopRight = 20,
            CornerRadiusBottomLeft = 20,
            CornerRadiusBottomRight = 20,
        };
    }

    public override void _Draw() {
        if (Data == null) {
            Data = new VehicleDashboardData();
        }

        DrawPanelBackground();

        float speedFraction = Mathf.Clamp(Data.SpeedKmh / Mathf.Max(Data.SpeedGaugeMaxKmh, 1f), 0f, 1f);
        DrawGauge(DashboardLayout.SpeedCenter, speedFraction, SpeedAccent, 0f);

        float rpmMax = Mathf.Max(Data.EngineMaxRpm, 1f);
        float rpmFraction = Mathf.Clamp(Data.EngineRpm / rpmMax, 0f, 1f);
        float redlineFraction = Mathf.Clamp(Data.EngineRedlineRpm / rpmMax, 0f, 1f);
        DrawGauge(DashboardLayout.RpmCenter, rpmFraction, RpmAccent, redlineFraction);

        DrawIndicatorArrow(DashboardLayout.LeftArrowCenter, left: true,
            lit: Data.IndicatorBlinkOn && (Data.Hazard || Data.IndicatorLeft));
        DrawIndicatorArrow(DashboardLayout.RightArrowCenter, left: false,
            lit: Data.IndicatorBlinkOn && (Data.Hazard || Data.IndicatorRight));

        var airRect = new Rect2(DashboardLayout.AirBarPosition,
            new Vector2(DashboardLayout.BarWidth, DashboardLayout.BarHeight));
        var brakeRect = new Rect2(DashboardLayout.BrakeBarPosition,
            new Vector2(DashboardLayout.BarWidth, DashboardLayout.BarHeight));
        DrawBar(airRect, Mathf.Clamp(Data.ReservoirPressureBar / Mathf.Max(Data.AirNominalBar, 0.1f), 0f, 1f),
            ReservoirColor);
        float brakeFraction = Data.BrakePressureBar > 0.01f
            ? Data.BrakePressureBar / Mathf.Max(Data.AirMaxServiceBar, 0.1f)
            : Data.Brake;
        DrawBar(brakeRect, Mathf.Clamp(brakeFraction, 0f, 1f), BrakeBarColor);

        var retarderRect = new Rect2(DashboardLayout.RetarderBarPosition,
            new Vector2(DashboardLayout.BarWidth, DashboardLayout.BarHeight + 4f));
        DrawRetarderSegments(retarderRect, Data.RetarderLevel, Data.RetarderLevelCount);

        DrawDivider(new Vector2(DashboardLayout.CenterX - 168f, 24f));
        DrawDivider(new Vector2(DashboardLayout.CenterX + 168f, 24f));
    }

    private void DrawPanelBackground() {
        var rect = new Rect2(Vector2.Zero, new Vector2(DashboardLayout.PanelWidth, DashboardLayout.PanelHeight));
        if (_panelStyle != null) {
            DrawStyleBox(_panelStyle, rect);
        } else {
            DrawRect(rect, new Color(0.045f, 0.055f, 0.075f, 0.88f));
        }

        // Thin accent lines top/bottom for the "glass cockpit" look.
        DrawLine(new Vector2(30f, 2f), new Vector2(DashboardLayout.PanelWidth - 30f, 2f),
            new Color(0.4f, 0.8f, 1f, 0.35f), 1.5f, true);
        DrawLine(new Vector2(30f, DashboardLayout.PanelHeight - 2f),
            new Vector2(DashboardLayout.PanelWidth - 30f, DashboardLayout.PanelHeight - 2f),
            new Color(0.4f, 0.8f, 1f, 0.12f), 1f, true);
    }

    private void DrawDivider(Vector2 top) {
        DrawLine(top, top + new Vector2(0f, DashboardLayout.PanelHeight - 52f),
            new Color(1f, 1f, 1f, 0.06f), 1f, true);
    }

    /// <summary>Draws one 250° gauge: background track, red zone, value arc, ticks and needle.</summary>
    private void DrawGauge(Vector2 center, float fraction, Color accent, float redlineFraction) {
        const float radius = DashboardLayout.GaugeRadius;
        float start = Mathf.DegToRad(DashboardLayout.GaugeStartDegrees);
        float end = Mathf.DegToRad(DashboardLayout.GaugeStartDegrees + DashboardLayout.GaugeSweepDegrees);
        fraction = Mathf.Clamp(fraction, 0f, 1f);

        // Slight inner glow so the dial reads as a physical instrument.
        DrawCircle(center, radius + 8f, new Color(1f, 1f, 1f, 0.02f));
        DrawArc(center, radius, start, end, 72, TrackColor, 9f, true);

        if (redlineFraction > 0.01f && redlineFraction < 1f) {
            float redStart = start + (end - start) * redlineFraction;
            DrawArc(center, radius, redStart, end, 32, RedlineColor, 9f, true);
        }

        if (fraction > 0.002f) {
            float valueEnd = start + (end - start) * fraction;
            DrawArc(center, radius, start, valueEnd, 72, accent, 9f, true);
        }

        // Ticks: 12 divisions, every third one longer/brighter.
        const int divisions = 12;
        for (int i = 0; i <= divisions; i++) {
            float angle = start + (end - start) * i / divisions;
            var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            bool major = i % 3 == 0;
            float inner = major ? radius - 15f : radius - 8f;
            DrawLine(center + dir * inner, center + dir * (radius - 2f),
                major ? TickColor : DimTickColor, major ? 2f : 1f, true);
        }

        // Needle + hub.
        float needleAngle = start + (end - start) * fraction;
        var needleDir = new Vector2(Mathf.Cos(needleAngle), Mathf.Sin(needleAngle));
        DrawLine(center + needleDir * 10f, center + needleDir * (radius - 20f), accent, 3f, true);
        DrawCircle(center, 6f, new Color(0.85f, 0.9f, 1f, 0.9f));
        DrawCircle(center, 3f, new Color(0.08f, 0.1f, 0.14f));
    }

    private void DrawBar(Rect2 rect, float fraction, Color fill) {
        DrawRect(rect, new Color(1f, 1f, 1f, 0.09f));
        if (fraction > 0.001f) {
            DrawRect(new Rect2(rect.Position, new Vector2(rect.Size.X * fraction, rect.Size.Y)), fill);
        }

        DrawRect(rect, new Color(1f, 1f, 1f, 0.16f), false, 1f);
    }

    private void DrawRetarderSegments(Rect2 rect, int level, int levelCount) {
        int count = Mathf.Clamp(levelCount, 1, 6);
        float gap = 3f;
        float segmentWidth = (rect.Size.X - gap * (count - 1)) / count;
        for (int i = 0; i < count; i++) {
            var segment = new Rect2(
                rect.Position + new Vector2(i * (segmentWidth + gap), 0f),
                new Vector2(segmentWidth, rect.Size.Y));
            DrawRect(segment, i < level ? RetarderColor : RetarderIdleColor);
        }
    }

    private void DrawIndicatorArrow(Vector2 center, bool left, bool lit) {
        Color color = lit ? IndicatorLitColor : IndicatorDimColor;
        if (lit) {
            DrawCircle(center, 20f, new Color(1f, 0.6f, 0.1f, 0.12f));
        }

        const float halfHeight = 13f;
        const float gap = 3f;
        const float tip = 13f;
        const float tail = 12f;
        Vector2[] points = left
            ? new[] {
                center + new Vector2(-tip, 0f),
                center + new Vector2(4f, -halfHeight),
                center + new Vector2(4f, -gap),
                center + new Vector2(tail, -gap),
                center + new Vector2(tail, gap),
                center + new Vector2(4f, gap),
                center + new Vector2(4f, halfHeight),
            }
            : new[] {
                center + new Vector2(tip, 0f),
                center + new Vector2(-4f, -halfHeight),
                center + new Vector2(-4f, -gap),
                center + new Vector2(-tail, -gap),
                center + new Vector2(-tail, gap),
                center + new Vector2(-4f, gap),
                center + new Vector2(-4f, halfHeight),
            };
        DrawColoredPolygon(points, color);
    }
}
