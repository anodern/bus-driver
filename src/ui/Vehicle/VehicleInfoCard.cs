using System;
using System.Globalization;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Vehicle;

/// <summary>
/// Corner vehicle gauge cluster: a transparent ETS2-style tachometer ring with the speed in the
/// centre and a floating bottom strip for lamps, fuel/battery and air pressure.
///
/// <para>Data comes from <see cref="VehicleDashboardHud"/> in <c>DataOnly</c> mode, so the corner
/// card and the debug dashboard share the same snapshot code (no duplicated vehicle queries). The
/// cluster deliberately draws no rectangular panel: only the circular dial and the bottom capsule
/// are painted, the rest of the control is transparent.</para>
/// </summary>
public partial class VehicleInfoCard : CanvasLayer {
    public const int CardLayer = 9;

    public const int DesignWidth = 320;
    public const int DesignHeight = 372;
    public const float RingMaxRpm = 3000f;

    static readonly Color Needle = new("d23b3b");
    static readonly Color LampGreen = new("7ed321");
    static readonly Color LampAmber = new("e2a64a");
    static readonly Color TextDim = new("8f979f");
    static readonly Color TextFaint = new("687078");
    static readonly Color Cyan = new("7fb6d9");

    readonly UiMetrics _metrics = new();

    VehicleController? _target;
    VehicleDashboardHud _source = null!;
    Control _root = null!;
    Control _cluster = null!;
    GaugeFace _face = null!;
    GaugeNeedle _needle = null!;
    GaugeStrip _strip = null!;
    Label _speed = null!;
    Label _unit = null!;
    Label _gear = null!;

    /// <summary>Vehicle whose state is shown; can be swapped when the player changes bus.</summary>
    public VehicleController? Target {
        get => _target;
        set {
            _target = value;
            if (_source != null) {
                _source.Target = value;
                _source.Refresh();
            }
        }
    }

    /// <summary>Latest dashboard snapshot (for tests/scenes).</summary>
    public VehicleDashboardData Data => _source?.Data ?? new VehicleDashboardData();

    public override void _Ready() {
        Layer = CardLayer;
        Name = "VehicleInfoCard";
        ProcessMode = ProcessModeEnum.Always;

        _source = new VehicleDashboardHud {
            Name = "DashboardData",
            DataOnly = true,
            ProcessMode = ProcessModeEnum.Disabled,
        };
        AddChild(_source);
        _source.Target = _target;
        _source.Refresh();

        _metrics.Update(GetViewport().GetVisibleRect().Size);

        _root = new Control {
            Name = "VehicleInfoRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _root.Theme = UiThemeFactory.Build(_metrics);
        AddChild(_root);

        _cluster = new Control {
            Name = "GaugeCluster",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorTop = 1f,
            AnchorRight = 0f,
            AnchorBottom = 1f,
        };
        _root.AddChild(_cluster);

        _face = new GaugeFace { Name = "GaugeFace", OwnerCard = this, MouseFilter = Control.MouseFilterEnum.Ignore };
        _needle = new GaugeNeedle { Name = "GaugeNeedle", OwnerCard = this, MouseFilter = Control.MouseFilterEnum.Ignore };
        _strip = new GaugeStrip { Name = "GaugeStrip", OwnerCard = this, MouseFilter = Control.MouseFilterEnum.Ignore };
        foreach (Control layer in new Control[] { _face, _needle, _strip }) {
            layer.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _cluster.AddChild(layer);
        }

        _speed = MakeLabel("Speed", HorizontalAlignment.Center, 42);
        _unit = MakeLabel("Unit", HorizontalAlignment.Center, 9);
        _gear = MakeLabel("Gear", HorizontalAlignment.Center, 11);
        _unit.Text = "km/h";

        GetViewport().SizeChanged += OnViewportSizeChanged;
        Layout();
        UpdateReadout();
    }

    public override void _ExitTree() {
        try {
            GetViewport().SizeChanged -= OnViewportSizeChanged;
        } catch (ObjectDisposedException) {
            // Viewport already gone (headless quit).
        }
    }

    public override void _Process(double delta) {
        if (_target == null) {
            return;
        }
        if (!GodotObject.IsInstanceValid(_target)) {
            _target = null;
            _source.Target = null;
            return;
        }

        _source.Refresh();
        UpdateReadout();
    }

    private void UpdateReadout() {
        VehicleDashboardData data = _source.Data;
        _needle.SetRpm(data.EngineRpm);
        SetText(_speed, Mathf.RoundToInt(data.SpeedKmh).ToString(CultureInfo.InvariantCulture));
        SetText(_gear, string.IsNullOrEmpty(data.GearLabel) ? "N" : data.GearLabel);
        _strip.SetData(data);
    }

    private Label MakeLabel(string name, HorizontalAlignment alignment, int designFontSize) {
        var label = new Label {
            Name = name,
            Text = "",
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeColorOverride("font_color", new Color("f5f5f5"));
        label.AddThemeFontSizeOverride("font_size", _metrics.Px(designFontSize));
        _cluster.AddChild(label);
        return label;
    }

    private static void SetText(Label label, string text) {
        if (!string.Equals(label.Text, text, StringComparison.Ordinal)) {
            label.Text = text;
        }
    }

    private void OnViewportSizeChanged() {
        _metrics.Update(GetViewport().GetVisibleRect().Size);
        Layout();
    }

    private void Layout() {
        float s = _metrics.Scale;
        _cluster.OffsetLeft = _metrics.Px(24f);
        _cluster.OffsetTop = -_metrics.Px(24f + DesignHeight);
        _cluster.OffsetRight = _metrics.Px(24f + DesignWidth);
        _cluster.OffsetBottom = -_metrics.Px(24f);

        _speed.Position = new Vector2(0f, 104f * s);
        _speed.Size = new Vector2(DesignWidth * s, 64f * s);
        _speed.AddThemeFontSizeOverride("font_size", Mathf.Max(20, _metrics.Px(42f)));
        _unit.Position = new Vector2(0f, 168f * s);
        _unit.Size = new Vector2(DesignWidth * s, 18f * s);
        _unit.AddThemeFontSizeOverride("font_size", Mathf.Max(8, _metrics.Px(9f)));
        _gear.Position = new Vector2(0f, 184f * s);
        _gear.Size = new Vector2(DesignWidth * s, 20f * s);
        _gear.AddThemeFontSizeOverride("font_size", Mathf.Max(9, _metrics.Px(11f)));

        _face.QueueRedraw();
        _needle.QueueRedraw();
        _strip.QueueRedraw();
    }

    // ---------------------------------------------------------------- static dial

    sealed partial class GaugeFace : Control {
        internal VehicleInfoCard OwnerCard = null!;

        static readonly Color FaceCenter = new("4e5052");
        static readonly Color FaceEdge = new("18191a");
        static readonly Color Bezel = new("121314");
        static readonly Color BezelHi = new("808284");

        public override void _Draw() {
            float s = Size.X / DesignWidth;
            if (s <= 0.001f) {
                return;
            }
            var c = new Vector2(160f * s, 150f * s);
            float r = 118f * s;
            Font font = GetThemeDefaultFont() ?? ThemeDB.FallbackFont;

            for (int i = 60; i > 0; i--) {
                float t = i / 60f;
                var color = new Color(
                    Mathf.Lerp(FaceCenter.R, FaceEdge.R, t),
                    Mathf.Lerp(FaceCenter.G, FaceEdge.G, t),
                    Mathf.Lerp(FaceCenter.B, FaceEdge.B, t));
                DrawCircle(c, r * t, color, filled: true, width: -1f, antialiased: false);
            }

            DrawArc(c, r - 3f * s, Mathf.DegToRad(195f), Mathf.DegToRad(335f), 48,
                new Color(1f, 1f, 1f, 0.07f), 10f * s, true);
            DrawArc(c, r, Mathf.DegToRad(20f), Mathf.DegToRad(160f), 48,
                new Color(0f, 0f, 0f, 0.28f), 7f * s, true);
            DrawArc(c, r + 6f * s, 0f, Mathf.Tau, 96, Bezel, 8f * s, true);
            DrawArc(c, r, 0f, Mathf.Tau, 96, BezelHi, 1.5f * s, true);

            float start = Mathf.DegToRad(150f);
            const float sweep = 240f;
            for (int i = 0; i <= 30; i++) {
                float angle = start + Mathf.DegToRad(sweep) * (i / 30f);
                bool major = i % 5 == 0;
                float outer = r - 8f * s;
                float inner = r - (major ? 26f : 18f) * s;
                var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                DrawLine(c + dir * inner, c + dir * outer,
                    major ? new Color("f6f7f8") : new Color("aeb0b2"),
                    (major ? 2.4f : 1.2f) * s, true);
            }

            DrawArc(c, r - 30f * s,
                start + Mathf.DegToRad(sweep) * (1900f / RingMaxRpm),
                start + Mathf.DegToRad(sweep) * (2200f / RingMaxRpm),
                32, Needle, 2.2f * s, true);

            int fontSize = Mathf.Max(8, Mathf.RoundToInt(13f * s));
            foreach (int value in new[] { 0, 10, 15, 20, 25, 30 }) {
                float angle = start + Mathf.DegToRad(sweep) * (value / 30f);
                var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                DrawCentered(font, c + dir * (r - 44f * s), value.ToString(CultureInfo.InvariantCulture),
                    fontSize, new Color("fafafa"));
            }
        }

        private void DrawCentered(Font font, Vector2 center, string text, int size, Color color) {
            Vector2 measured = font.GetStringSize(text, HorizontalAlignment.Left, -1f, size);
            DrawString(font, center + new Vector2(-measured.X * 0.5f, measured.Y * 0.35f), text,
                HorizontalAlignment.Left, -1f, size, color);
        }
    }

    // ---------------------------------------------------------------- needle

    sealed partial class GaugeNeedle : Control {
        internal VehicleInfoCard OwnerCard = null!;
        float _rpm;

        public void SetRpm(float rpm) {
            float clamped = Mathf.Clamp(rpm, 0f, RingMaxRpm);
            if (Mathf.Abs(clamped - _rpm) < 0.5f) {
                return;
            }
            _rpm = clamped;
            QueueRedraw();
        }

        public override void _Draw() {
            float s = Size.X / DesignWidth;
            if (s <= 0.001f) {
                return;
            }
            var c = new Vector2(160f * s, 150f * s);
            float r = 118f * s;
            float angle = Mathf.DegToRad(150f + 240f * (_rpm / RingMaxRpm));
            var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            var side = new Vector2(-dir.Y, dir.X);
            Vector2 tip = c + dir * (r - 18f * s);
            Vector2 back = c - dir * 14f * s;
            Vector2 normal = side * 4.5f * s;
            DrawColoredPolygon(new[] { tip, back + normal, back - normal }, Needle);
            // The needle disappears under the raised centre disc; labels are drawn above both.
            for (int i = 5; i >= 1; i--) {
                int shade = Mathf.RoundToInt(Mathf.Lerp(68f, 56f, i / 5f));
                DrawCircle(c, 52f * s * (i / 5f), new Color(shade / 255f, (shade + 1) / 255f, (shade + 2) / 255f));
            }
            DrawArc(c, 52f * s, 0f, Mathf.Tau, 48, new Color("808284"), 1.3f * s, true);
            DrawCircle(c, 6f * s, new Color("0f0f10"));
            DrawArc(c, 6f * s, 0f, Mathf.Tau, 24, Needle, 1.5f * s, true);
        }
    }

    // ---------------------------------------------------------------- bottom strip

    sealed partial class GaugeStrip : Control {
        internal VehicleInfoCard OwnerCard = null!;

        bool _indicatorLeft;
        bool _indicatorRight;
        bool _hazard;
        bool _blink;
        bool _headlights;
        bool _parkingBrake;
        bool _abs;
        bool _electric;
        float _soc;
        float _range;
        float _air;
        float _airNominal = 8f;
        bool _lowAir;
        bool _wipers;
        float _brake;
        float _throttle;

        StyleBoxFlat _style = null!;

        public override void _Ready() {
            _style = new StyleBoxFlat {
                BgColor = new Color(0.05f, 0.06f, 0.07f, 0.92f),
                BorderColor = new Color(0.20f, 0.21f, 0.23f),
            };
            _style.SetCornerRadiusAll(18);
            _style.SetBorderWidthAll(1);
        }

        public void SetData(VehicleDashboardData data) {
            bool changed =
                _indicatorLeft != data.IndicatorLeft ||
                _indicatorRight != data.IndicatorRight ||
                _hazard != data.Hazard ||
                _blink != data.IndicatorBlinkOn ||
                _headlights != data.HeadlightsOn ||
                _parkingBrake != data.ParkingBrake ||
                _abs != data.AbsActive ||
                _electric != data.Electrified ||
                Mathf.Abs(_soc - data.Soc) > 0.002f ||
                Mathf.Abs(_range - data.RangeKmEstimate) > 0.5f ||
                Mathf.Abs(_air - data.ReservoirPressureBar) > 0.02f ||
                Mathf.Abs(_airNominal - data.AirNominalBar) > 0.02f ||
                _lowAir != data.LowPressureWarning ||
                _wipers != data.WipersActive ||
                Mathf.Abs(_brake - data.Brake) > 0.005f ||
                Mathf.Abs(_throttle - data.Throttle) > 0.005f;

            _indicatorLeft = data.IndicatorLeft;
            _indicatorRight = data.IndicatorRight;
            _hazard = data.Hazard;
            _blink = data.IndicatorBlinkOn;
            _headlights = data.HeadlightsOn;
            _parkingBrake = data.ParkingBrake;
            _abs = data.AbsActive;
            _electric = data.Electrified;
            _soc = data.Soc;
            _range = data.RangeKmEstimate;
            _air = data.ReservoirPressureBar;
            _airNominal = Mathf.Max(data.AirNominalBar, 0.1f);
            _lowAir = data.LowPressureWarning;
            _wipers = data.WipersActive;
            _brake = data.Brake;
            _throttle = data.Throttle;

            if (changed) {
                QueueRedraw();
            }
        }

        public override void _Draw() {
            float s = Size.X / DesignWidth;
            if (s <= 0.001f || _style == null) {
                return;
            }
            var rect = new Rect2(12f * s, 286f * s, 296f * s, 74f * s);
            DrawStyleBox(_style, rect);

            Font font = GetThemeDefaultFont() ?? ThemeDB.FallbackFont;
            int textSize = Mathf.Max(8, Mathf.RoundToInt(10f * s));
            int tinySize = Mathf.Max(7, Mathf.RoundToInt(7f * s));
            float lampY = 302f * s;

            bool leftOn = _indicatorLeft && (!_hazard || _blink);
            bool rightOn = _indicatorRight && (!_hazard || _blink);
            DrawArrow(font, 30f * s, lampY, 6.2f * s, leftOn ? LampGreen : TextFaint, left: true);
            DrawArrow(font, 76f * s, lampY, 6.2f * s, rightOn ? LampGreen : TextFaint, left: false);
            DrawBeam(font, 122f * s, lampY, 6.6f * s, _headlights ? LampGreen : TextFaint, fog: false);
            DrawBeam(font, 168f * s, lampY, 6.0f * s, TextFaint, fog: true);
            DrawParking(font, 214f * s, lampY, 6.6f * s, _parkingBrake ? Needle : TextFaint, textSize);
            DrawString(font, new Vector2(248f * s, lampY + 3f * s), "ABS", HorizontalAlignment.Left,
                -1f, tinySize, _abs ? LampAmber : TextFaint);

            // Fuel / battery row.
            string fuelLabel = _electric
                ? UiL10n.Tr("ui_hud_battery", "Battery")
                : UiL10n.Tr("ui_hud_fuel", "Fuel");
            DrawString(font, new Vector2(24f * s, 337f * s), fuelLabel, HorizontalAlignment.Left,
                -1f, textSize, TextDim);
            int fuelSegments = 12;
            int fuelFilled = _electric ? Mathf.RoundToInt(_soc * fuelSegments) : 0;
            DrawSegments(58f * s, 330f * s, 132f * s, fuelSegments, fuelFilled, 7f * s,
                _electric ? Cyan : new Color("ececee"));
            string fuelValue = _electric
                ? $"{Mathf.RoundToInt(_soc * 100f)}% · {Mathf.RoundToInt(_range)} km"
                : "—";
            DrawRight(font, 300f * s, 337f * s, fuelValue, textSize,
                _electric ? Cyan : TextFaint);

            // Air row.
            DrawString(font, new Vector2(24f * s, 354f * s), UiL10n.Tr("ui_hud_air", "Air"), HorizontalAlignment.Left,
                -1f, textSize, TextDim);
            float airFraction = Mathf.Clamp(_air / _airNominal, 0f, 1f);
            DrawSegments(58f * s, 348f * s, 132f * s, 10, Mathf.RoundToInt(airFraction * 10f), 7f * s,
                _lowAir ? Needle : new Color("ececee"));
            DrawRight(font, 300f * s, 354f * s, $"{_air:0.0} bar", textSize,
                _lowAir ? Needle : TextDim);

            // Brake/throttle micro-bars are intentionally not drawn here: the debug dashboard owns
            // pedal details; this strip is the driver-facing lamp/fuel/air panel.
            _ = _wipers;
            _ = _brake;
            _ = _throttle;
        }

        private void DrawArrow(Font font, float x, float y, float r, Color color, bool left) {
            float dir = left ? -1f : 1f;
            DrawLine(new Vector2(x - r * dir, y), new Vector2(x + r * 0.4f * dir, y), color, 1.5f, true);
            DrawColoredPolygon(new[] {
                new Vector2(x + r * dir, y),
                new Vector2(x - r * 0.35f * dir, y - r * 0.7f),
                new Vector2(x - r * 0.35f * dir, y + r * 0.7f),
            }, color);
        }

        private void DrawBeam(Font font, float x, float y, float r, Color color, bool fog) {
            DrawArc(new Vector2(x, y), r * 0.8f, Mathf.DegToRad(110f), Mathf.DegToRad(250f),
                20, color, 1.3f, true);
            for (int i = 0; i < 3; i++) {
                float dy = (i - 1) * r * 0.55f;
                DrawLine(new Vector2(x - r * 0.1f, y + dy), new Vector2(x + r * 0.9f, y + dy),
                    color, 1.2f, true);
            }
            if (fog) {
                DrawLine(new Vector2(x - r * 0.9f, y + r), new Vector2(x + r * 0.3f, y + r),
                    color, 1.2f, true);
            }
        }

        private void DrawParking(Font font, float x, float y, float r, Color color, int size) {
            DrawArc(new Vector2(x, y), r, 0f, Mathf.Tau, 24, color, 1.2f, true);
            Vector2 measured = font.GetStringSize("P", HorizontalAlignment.Left, -1f, size);
            DrawString(font, new Vector2(x - measured.X * 0.5f, y + measured.Y * 0.35f), "P",
                HorizontalAlignment.Left, -1f, size, color);
        }

        private void DrawSegments(float x, float y, float width, int count, int filled, float height,
            Color color) {
            float gap = 2f;
            float segment = (width - gap * (count - 1)) / count;
            for (int i = 0; i < count; i++) {
                Color fill = i < filled ? color : new Color("303234");
                DrawRect(new Rect2(x + i * (segment + gap), y, segment, height), fill);
            }
        }

        private void DrawRight(Font font, float x, float y, string text, int size, Color color) {
            Vector2 measured = font.GetStringSize(text, HorizontalAlignment.Left, -1f, size);
            DrawString(font, new Vector2(x - measured.X, y), text, HorizontalAlignment.Left,
                -1f, size, color);
        }
    }
}
