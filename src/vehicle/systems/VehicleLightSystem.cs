using Godot;

namespace BusDriver.Vehicle;

/// <summary>Headlight selector position (real buses also have a parking-light position, not needed yet).</summary>
public enum HeadlightMode {
    Off,
    LowBeam,
    HighBeam,
}

/// <summary>
/// Exterior lighting controller: headlights (off/low/high), indicators, hazards, brake lights and
/// reverse lights. It takes over the lights created by <c>VehicleLights.Attach</c> (root node
/// <c>"VehicleLights"</c>) and adds the amber indicator / white reverse lamps, so the visual state
/// always follows the driver commands and the brake pedal.
///
/// <para><b>Idempotent by construction.</b> Every update recomputes the desired state from the
/// state machine and assigns visibility / energy; no toggling, so calling <see cref="Update"/> twice
/// or with a stale state cannot desynchronise the lamps. Lamp nodes are resolved lazily, because
/// <see cref="VehicleController"/> creates this system before <c>VehicleLoader</c> attaches the
/// lights; a vehicle without a <c>VehicleLights</c> root still runs the headlight/indicator state
/// machine (only the visual is absent).</para>
///
/// <para><b>Night scene.</b> When the lights appear already switched on by
/// <c>VehicleLights.Attach</c> (the data-driven <c>MaterialGlobals.LampsOn</c> case), the selector
/// adopts <see cref="HeadlightMode.LowBeam"/> instead of forcing the night headlights off; once the
/// driver cycles the stalk (<see cref="VehicleCommandState.LightsCycle"/>) the driver selection wins.</para>
/// </summary>
public sealed class VehicleLightSystem {
    /// <summary>Blink frequency of the turn indicators / hazards, Hz (~1.5 Hz is the ECE norm).</summary>
    public const float BlinkFrequencyHz = 1.5f;

    /// <summary>Energy used by an indicator lamp at full brightness.</summary>
    private const float IndicatorEnergy = 1.3f;

    /// <summary>Omni range of an indicator lamp, metres.</summary>
    private const float IndicatorRange = 2.6f;

    /// <summary>Energy used by a reverse lamp while reversing.</summary>
    private const float ReverseEnergy = 1.1f;

    /// <summary>Omni range of a reverse lamp, metres.</summary>
    private const float ReverseRange = 3.0f;

    /// <summary>Energy of the brake (tail) lamps when the service brake is applied.</summary>
    private const float TaillightBrakeEnergy = 2.6f;

    /// <summary>
    /// Regen torque at the driven wheels (N·m) that saturates the brake lamps when regenerative
    /// braking is the only brake force. Project policy (not a type-approval claim): a visibly strong
    /// regen lights the lamps fully, weak low-speed regen keeps them dim rather than blinking on/off.
    /// </summary>
    private const float RegenBrakeLampFullTorqueNm = 12000f;

    /// <summary>Minimum lamp factor once regen is actually braking (so a light brake is still visible).</summary>
    private const float RegenBrakeLampMinFactor = 0.55f;

    /// <summary>Fallback brake-lamp energy when <c>VehicleLights.Attach</c> did not plant its meta.</summary>
    private const float TaillightFallbackEnergy = 0.5f;

    /// <summary>Fallback headlight energy when the node carries no cached base energy.</summary>
    private const float HeadlightFallbackEnergy = 4.0f;

    /// <summary>Fallback headlight spot range, metres.</summary>
    private const float HeadlightFallbackRange = 70f;

    /// <summary>High beam energy / range multiplier relative to the low-beam values.</summary>
    private const float HighBeamEnergyFactor = 1.8f;
    private const float HighBeamRangeFactor = 1.35f;

    /// <summary>
    /// Meta key on the light nodes used by <c>VehicleLights.SetEnabled</c> to remember the original
    /// energy (that class keeps the constant private, so it is mirrored here).
    /// </summary>
    private const string BaseEnergyMeta = "vehicle_light_energy";

    private static readonly Color IndicatorAmber = new(1.0f, 0.55f, 0.05f);
    private static readonly Color ReverseWhite = new(1.0f, 0.97f, 0.88f);

    private readonly VehicleController _vehicle;

    private Node3D? _lightsRoot;
    private SpotLight3D? _headlightL;
    private SpotLight3D? _headlightR;
    private OmniLight3D? _taillightL;
    private OmniLight3D? _taillightR;

    private Node3D? _lampRoot;
    private readonly Lamp?[] _indicatorLamps = new Lamp?[4];
    private readonly Lamp?[] _reverseLamps = new Lamp?[2];

    private bool _resolved;
    private float _resolveTimer;

    private float _headlightBaseEnergy = HeadlightFallbackEnergy;
    private float _headlightBaseRange = HeadlightFallbackRange;
    private float _taillightBaseEnergy = TaillightFallbackEnergy;
    private bool _taillightBaseVisible;
    private bool _userSelectedHeadlights;

    private float _blinkTimer;

    /// <summary>0..1 current brake-pedal application (scales the tail-lamp brightness).</summary>
    private float _brakeLightFactor;

    /// <summary>One physical lamp: the node, its OmniLight3D and the emissive bulb mesh.</summary>
    private sealed class Lamp {
        public Node3D Node = null!;
        public OmniLight3D Light = null!;
        public MeshInstance3D Bulb = null!;
    }

    public VehicleLightSystem(VehicleController vehicle) {
        _vehicle = vehicle;
    }

    /// <summary>Current headlight selector position.</summary>
    public HeadlightMode Mode { get; private set; } = HeadlightMode.Off;

    /// <summary>Left indicator on (blinking is driven by <see cref="IndicatorPhase"/>).</summary>
    public bool IndicatorLeft { get; private set; }

    /// <summary>Right indicator on.</summary>
    public bool IndicatorRight { get; private set; }

    /// <summary>Hazard lights on (both indicators blink regardless of stalk position).</summary>
    public bool Hazard { get; private set; }

    /// <summary>
    /// True while the brake lamps are lit: service brake or parking brake applied, or a real
    /// regenerative braking effect on an electrified vehicle (mere coasting does not light them).
    /// </summary>
    public bool BrakeLightOn { get; private set; }

    /// <summary>True while the reverse lamps are lit.</summary>
    public bool ReverseLightsOn { get; private set; }

    /// <summary>0..1 blink phase for the indicator lamps (square wave, ~1.5 Hz: 1 = lit half).</summary>
    public float IndicatorPhase { get; private set; }

    /// <summary>True during the lit half of the blink square wave.</summary>
    public bool BlinkOn => IndicatorPhase >= 0.5f;

    /// <summary>True when the left or right indicator (or the hazards) is selected.</summary>
    public bool IsBlinking => Hazard || IndicatorLeft || IndicatorRight;

    /// <summary>True when the headlights are not in the off position.</summary>
    public bool HeadlightsOn => Mode != HeadlightMode.Off;

    /// <summary>True when the lamp nodes were found and are being driven.</summary>
    public bool LampsResolved => _resolved;

    /// <summary>Human-readable status for the debug HUD.</summary>
    public string StatusLine => Mode switch {
        HeadlightMode.Off => "Off",
        HeadlightMode.LowBeam => "Low",
        _ => "High",
    };

    /// <summary>Sets the headlight selector directly (marks it as a driver selection).</summary>
    public void SetHeadlightMode(HeadlightMode mode) {
        _userSelectedHeadlights = true;
        Mode = mode;
    }

    /// <summary>Sets the turn indicators directly (gameplay/scripts); hazards are cancelled.</summary>
    public void SetIndicators(bool left, bool right) {
        Hazard = false;
        IndicatorLeft = left;
        IndicatorRight = right;
        if (left || right) {
            _blinkTimer = 0f;
        }
    }

    /// <summary>Switches the hazard lights on/off directly (gameplay/scripts).</summary>
    public void SetHazard(bool on) {
        Hazard = on;
        if (on) {
            IndicatorLeft = false;
            IndicatorRight = false;
            _blinkTimer = 0f;
        }
    }

    /// <summary>Advances the lighting state for one physics step.</summary>
    public void Update(VehicleInputState input, VehicleCommandState commands, DriverAidState aids, float dt) {
        if (!IsVehicleAlive() || dt <= 0f) {
            return;
        }

        HandleCommands(commands);
        AdvanceBlink(dt);
        EnsureResolved(dt);

        ApplyHeadlights();
        ApplyBrakeLights(input);
        ApplyIndicators();
        ApplyReverseLights();
    }

    // ---- commands / blink ---------------------------------------------------------------------

    private void HandleCommands(VehicleCommandState commands) {
        if (commands == null) {
            return;
        }

        if (commands.LightsCycle) {
            _userSelectedHeadlights = true;
            Mode = Mode switch {
                HeadlightMode.Off => HeadlightMode.LowBeam,
                HeadlightMode.LowBeam => HeadlightMode.HighBeam,
                _ => HeadlightMode.Off,
            };
        }

        if (commands.HazardToggle) {
            SetHazard(!Hazard);
        }

        if (commands.IndicatorLeft) {
            if (Hazard) {
                Hazard = false;
                IndicatorLeft = true;
                IndicatorRight = false;
            } else if (IndicatorLeft) {
                IndicatorLeft = false;
            } else {
                IndicatorLeft = true;
                IndicatorRight = false;
            }
        }

        if (commands.IndicatorRight) {
            if (Hazard) {
                Hazard = false;
                IndicatorRight = true;
                IndicatorLeft = false;
            } else if (IndicatorRight) {
                IndicatorRight = false;
            } else {
                IndicatorRight = true;
                IndicatorLeft = false;
            }
        }
    }

    private void AdvanceBlink(float dt) {
        if (!IsBlinking) {
            _blinkTimer = 0f;
            IndicatorPhase = 0f;
            return;
        }

        float period = 1f / BlinkFrequencyHz;
        _blinkTimer += dt;
        while (_blinkTimer >= period) {
            _blinkTimer -= period;
        }

        IndicatorPhase = _blinkTimer < period * 0.5f ? 1f : 0f;
    }

    // ---- lamp resolution ----------------------------------------------------------------------

    /// <summary>
    /// Resolves the <c>VehicleLights</c> nodes once. A vehicle whose loader attaches the lights after
    /// this system was constructed retries at most twice per second until they appear.
    /// </summary>
    private void EnsureResolved(float dt) {
        if (_resolved) {
            if (_lightsRoot != null && GodotObject.IsInstanceValid(_lightsRoot)) {
                return;
            }

            _resolved = false;
            _lampRoot = null;
        }

        _resolveTimer -= dt;
        if (_resolveTimer > 0f) {
            return;
        }

        _resolveTimer = 0.5f;

        if (_vehicle.GetNodeOrNull(VehicleLights.RootNodeName) is not Node3D root) {
            return;
        }

        _lightsRoot = root;
        _headlightL = root.GetNodeOrNull<SpotLight3D>("Headlight_L");
        _headlightR = root.GetNodeOrNull<SpotLight3D>("Headlight_R");
        _taillightL = root.GetNodeOrNull<OmniLight3D>("Taillight_L");
        _taillightR = root.GetNodeOrNull<OmniLight3D>("Taillight_R");

        if (_headlightL != null) {
            _headlightBaseEnergy = ReadBaseEnergy(_headlightL, HeadlightFallbackEnergy);
            _headlightBaseRange = _headlightL.SpotRange > 1f ? _headlightL.SpotRange : HeadlightFallbackRange;

            // VehicleLights.Attach may have switched the lights on from the night lighting profile;
            // adopt that as the initial selector position instead of forcing the lamps off.
            bool factoryOn = _headlightL.Visible && _headlightBaseEnergy > 0.01f;
            if (!_userSelectedHeadlights && Mode == HeadlightMode.Off && factoryOn) {
                Mode = HeadlightMode.LowBeam;
            }
        }

        if (_taillightL != null) {
            _taillightBaseEnergy = ReadBaseEnergy(_taillightL, TaillightFallbackEnergy);
            _taillightBaseVisible = _taillightL.Visible;
        }

        EnsureLamps(root);

        // Consider the lights resolved only once the real head/tail lamps exist; a different node
        // carrying the root name is retried later rather than being blindly driven.
        _resolved = _headlightL != null || _taillightL != null;
    }

    /// <summary>Reads the original energy cached by <c>VehicleLights.SetEnabled</c> (meta) or the current one.</summary>
    private static float ReadBaseEnergy(Light3D light, float fallback) {
        if (light.HasMeta(BaseEnergyMeta)) {
            float meta = light.GetMeta(BaseEnergyMeta).AsSingle();
            if (meta > 0.01f) {
                return meta;
            }
        }

        return light.LightEnergy > 0.01f ? light.LightEnergy : fallback;
    }

    /// <summary>Creates the amber indicator and white reverse lamps under the lights root (idempotent).</summary>
    private void EnsureLamps(Node3D root) {
        if (_lampRoot != null && GodotObject.IsInstanceValid(_lampRoot)) {
            return;
        }

        _lampRoot = new Node3D { Name = "IndicatorLamps" };
        root.AddChild(_lampRoot);

        Vector3 frontL = _headlightL?.Position ?? new Vector3(-1.05f, 0.95f, 5.4f);
        Vector3 frontR = _headlightR?.Position ?? new Vector3(1.05f, 0.95f, 5.4f);
        Vector3 rearL = _taillightL?.Position ?? new Vector3(-1.15f, 1.3f, -5.3f);
        Vector3 rearR = _taillightR?.Position ?? new Vector3(1.15f, 1.3f, -5.3f);

        // The head/tail lamps sit a few centimetres inside the body shell (VehicleLights defines
        // them from the mesh AABB). Push the visible indicator bulbs slightly outwards so the
        // emissive spheres are not hidden inside the body mesh.
        _indicatorLamps[0] = CreateLamp(_lampRoot, "Indicator_FL", frontL + new Vector3(-0.02f, -0.07f, 0.24f), IndicatorAmber);
        _indicatorLamps[1] = CreateLamp(_lampRoot, "Indicator_FR", frontR + new Vector3(0.02f, -0.07f, 0.24f), IndicatorAmber);
        _indicatorLamps[2] = CreateLamp(_lampRoot, "Indicator_RL", rearL + new Vector3(-0.02f, 0.05f, -0.24f), IndicatorAmber);
        _indicatorLamps[3] = CreateLamp(_lampRoot, "Indicator_RR", rearR + new Vector3(0.02f, 0.05f, -0.24f), IndicatorAmber);

        _reverseLamps[0] = CreateLamp(_lampRoot, "Reverse_L", rearL + new Vector3(0.24f, 0.05f, -0.24f), ReverseWhite);
        _reverseLamps[1] = CreateLamp(_lampRoot, "Reverse_R", rearR + new Vector3(-0.24f, 0.05f, -0.24f), ReverseWhite);
    }

    private static Lamp CreateLamp(Node3D parent, string name, Vector3 position, Color color) {
        var node = new Node3D { Name = name, Position = position };

        var light = new OmniLight3D {
            Name = "Light",
            LightColor = color,
            LightEnergy = 0f,
            OmniRange = name.StartsWith("Reverse") ? ReverseRange : IndicatorRange,
            OmniAttenuation = 1.0f,
            ShadowEnabled = false,
            Visible = false,
            DistanceFadeEnabled = false,
        };
        node.AddChild(light);

        var material = new StandardMaterial3D {
            AlbedoColor = color,
            EmissionEnabled = true,
            Emission = color,
            EmissionEnergyMultiplier = 4.0f,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        };
        var bulb = new MeshInstance3D {
            Name = "Bulb",
            Mesh = new SphereMesh { Radius = 0.06f, Height = 0.12f, RadialSegments = 8, Rings = 4 },
            MaterialOverride = material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        node.AddChild(bulb);

        parent.AddChild(node);
        return new Lamp { Node = node, Light = light, Bulb = bulb };
    }

    // ---- lamp application ---------------------------------------------------------------------

    private void ApplyHeadlights() {
        ApplyHeadlight(_headlightL);
        ApplyHeadlight(_headlightR);
    }

    private void ApplyHeadlight(SpotLight3D? light) {
        if (light == null || !GodotObject.IsInstanceValid(light)) {
            return;
        }

        switch (Mode) {
            case HeadlightMode.Off:
                light.Visible = false;
                light.LightEnergy = 0f;
                light.SpotRange = _headlightBaseRange;
                break;
            case HeadlightMode.LowBeam:
                light.Visible = true;
                light.LightEnergy = _headlightBaseEnergy;
                light.SpotRange = _headlightBaseRange;
                break;
            default: // HighBeam
                light.Visible = true;
                light.LightEnergy = _headlightBaseEnergy * HighBeamEnergyFactor;
                light.SpotRange = _headlightBaseRange * HighBeamRangeFactor;
                break;
        }
    }

    private void ApplyBrakeLights(VehicleInputState input) {
        // The brake lamps scale with pedal application: fully off with the pedal released, full
        // brightness at 1.0 (parking-brake lever counts as a pedal application).
        //
        // Electrified vehicles additionally light them for the *actual* regenerative braking effect:
        // the adapter only raises BrakeLampActive when regen really decelerates the driven wheels, so
        // lifting off / coasting without regen keeps the lamps dark. The contribution is scaled by
        // the applied regen torque (see RegenLampFactor), and the stronger of pedal and regen wins —
        // the result is recomputed from scratch every call, so the update stays idempotent.
        float factor = input == null
            ? 0f
            : Mathf.Clamp(Mathf.Max(input.Brake, input.Handbrake), 0f, 1f);
        factor = Mathf.Max(factor, RegenBrakeLightFactor());
        _brakeLightFactor = factor;
        BrakeLightOn = factor > 0.05f;
        ApplyTaillight(_taillightL);
        ApplyTaillight(_taillightR);
    }

    /// <summary>
    /// [0,1] brake-lamp factor contributed by regenerative braking. Zero for diesel vehicles and
    /// whenever the adapter reports no actual regen braking effect (coasting, regen limited out).
    /// Both electrified adapters follow the same policy: the lamp is driven by the *realized* regen
    /// braking effect/torque, never by a regen proposal or by mere deceleration.
    /// </summary>
    private float RegenBrakeLightFactor() {
        ElectricPowertrain? electric = _vehicle.Electric;
        if (electric != null) {
            return electric.BrakeLampActive ? RegenLampFactor(electric.RegenBrakeTorqueNm) : 0f;
        }

        HybridPowertrain? hybrid = _vehicle.Hybrid;
        if (hybrid != null) {
            return hybrid.BrakeLampActive ? RegenLampFactor(hybrid.RegenBrakeTorqueNm) : 0f;
        }

        return 0f;
    }

    private static float RegenLampFactor(float regenTorqueNm) {
        if (!float.IsFinite(regenTorqueNm) || regenTorqueNm <= 0f) {
            return 0f;
        }

        float fraction = Mathf.Clamp(regenTorqueNm / RegenBrakeLampFullTorqueNm, 0f, 1f);
        return Mathf.Lerp(RegenBrakeLampMinFactor, 1f, fraction);
    }

    private void ApplyTaillight(OmniLight3D? light) {
        if (light == null || !GodotObject.IsInstanceValid(light)) {
            return;
        }

        // Brake lamps must light up even when the tail lamps are off in daylight; otherwise the
        // night/dusk state set by VehicleLights.Attach is preserved.
        float energy = Mathf.Lerp(_taillightBaseEnergy, TaillightBrakeEnergy, _brakeLightFactor);
        light.Visible = _brakeLightFactor > 0.01f || _taillightBaseVisible;
        light.LightEnergy = light.Visible ? energy : 0f;
    }

    private void ApplyIndicators() {
        bool lit = BlinkOn;
        bool left = lit && (Hazard || IndicatorLeft);
        bool right = lit && (Hazard || IndicatorRight);

        SetLamp(_indicatorLamps[0], left, IndicatorEnergy);
        SetLamp(_indicatorLamps[1], right, IndicatorEnergy);
        SetLamp(_indicatorLamps[2], left, IndicatorEnergy);
        SetLamp(_indicatorLamps[3], right, IndicatorEnergy);
    }

    private void ApplyReverseLights() {
        bool reversing = _vehicle.ForwardSpeed < -0.3f
            || (_vehicle.Powertrain != null && _vehicle.Powertrain.Gear < 0);
        ReverseLightsOn = reversing;
        SetLamp(_reverseLamps[0], reversing, ReverseEnergy);
        SetLamp(_reverseLamps[1], reversing, ReverseEnergy);
    }

    private static void SetLamp(Lamp? lamp, bool on, float energy) {
        if (lamp == null
            || !GodotObject.IsInstanceValid(lamp.Node)
            || !GodotObject.IsInstanceValid(lamp.Light)
            || !GodotObject.IsInstanceValid(lamp.Bulb)) {
            return;
        }

        lamp.Node.Visible = on;
        lamp.Light.Visible = on;
        lamp.Light.LightEnergy = on ? energy : 0f;
        lamp.Bulb.Visible = on;
    }

    private bool IsVehicleAlive() => _vehicle != null && GodotObject.IsInstanceValid(_vehicle);
}
