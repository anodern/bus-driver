using Godot;

namespace BusDriver.Vehicle;

/// <summary>Wiper modes matching a classic bus stalk: off, intermittent, slow and fast.</summary>
public enum WiperMode {
    Off,
    Intermittent,
    Slow,
    Fast,
}

/// <summary>
/// Wiper state machine: cycles Off → Intermittent → Slow → Fast → Off (driven by
/// <see cref="VehicleCommandState.WiperCycle"/>), drives the bound <c>wipers</c> PMA animation
/// (looping) and exposes the current sweep speed for the HUD.
///
/// <para><b>Visual binding.</b> Slow/Fast play the looping clip continuously with
/// <c>AnimationPlayer.SpeedScale</c> set from <see cref="SpeedFactor"/>. Intermittent plays exactly
/// one sweep (one clip duration) and then pauses the clip for <see cref="IntermittentPauseSeconds"/>,
/// which is what a real interval relay does. A vehicle without the clip (or without any animated
/// model at all) still runs the full mode logic — only the visual is absent.</para>
/// </summary>
public sealed class WiperSystem {
    /// <summary>Fallback sweep duration when the vehicle has no <c>wipers</c> clip (seconds).</summary>
    public const float FallbackSweepSeconds = 1.2f;

    /// <summary>Pause between two intermittent sweeps (seconds).</summary>
    public const float IntermittentPauseSeconds = 2.5f;

    private const float MinSweepSeconds = 0.2f;

    private readonly VehicleController _vehicle;

    /// <summary>Time spent in the current intermittent phase (sweep elapsed or pause remaining).</summary>
    private float _intermittentTimer;

    /// <summary>True while an intermittent mode is in its sweep phase (false = pause phase).</summary>
    private bool _intermittentSweeping;

    /// <summary>True when the wipers clip is currently playing (so we do not restart it every step).</summary>
    private bool _running;

    public WiperSystem(VehicleController vehicle) {
        _vehicle = vehicle;
    }

    /// <summary>Current wiper mode.</summary>
    public WiperMode Mode { get; private set; } = WiperMode.Off;

    /// <summary>Normalized sweep speed [0..1] for animation playback / HUD.</summary>
    public float SpeedFactor => Mode switch {
        WiperMode.Intermittent => 0.25f,
        WiperMode.Slow => 0.6f,
        WiperMode.Fast => 1f,
        _ => 0f,
    };

    /// <summary>Animation speed multiplier applied to the wipers clip (0 when no clip is bound).</summary>
    public float AnimationSpeedScale => Mode switch {
        WiperMode.Intermittent => 0.6f,
        WiperMode.Slow => 0.6f,
        WiperMode.Fast => 1f,
        _ => 0f,
    };

    /// <summary>True while the wipers are moving (false in the pause phase of intermittent mode).</summary>
    public bool IsWiping => Mode != WiperMode.Off
        && !(Mode == WiperMode.Intermittent && !_intermittentSweeping);

    /// <summary>True when the vehicle declares a <c>wipers</c> PMA clip.</summary>
    public bool HasWiperAnimation =>
        IsVehicleAlive() && VehicleAnimationSet.IsBound(_vehicle.Animations, VehicleAnimationSet.WipersKey);

    /// <summary>Seconds until the next intermittent sweep starts (0 when not waiting).</summary>
    public float IntermittentPauseRemaining => Mode == WiperMode.Intermittent && !_intermittentSweeping
        ? Mathf.Max(_intermittentTimer, 0f)
        : 0f;

    /// <summary>Human-readable status for the debug HUD.</summary>
    public string StatusLine => Mode switch {
        WiperMode.Off => "Off",
        WiperMode.Intermittent => _intermittentSweeping ? "Intermittent" : "Intermittent (pause)",
        WiperMode.Slow => "Slow",
        _ => "Fast",
    };

    /// <summary>Returns the next mode in the off → intermittent → slow → fast → off cycle.</summary>
    public static WiperMode NextMode(WiperMode mode) => mode switch {
        WiperMode.Off => WiperMode.Intermittent,
        WiperMode.Intermittent => WiperMode.Slow,
        WiperMode.Slow => WiperMode.Fast,
        _ => WiperMode.Off,
    };

    /// <summary>Sets the mode directly (gameplay/scripting shortcut, equivalent to cycling to it).</summary>
    public void SetMode(WiperMode mode) {
        Mode = mode;
        _intermittentTimer = 0f;
        _intermittentSweeping = mode == WiperMode.Intermittent;

        switch (mode) {
            case WiperMode.Off:
                StopWipers();
                ResetSpeedScale();
                break;
            case WiperMode.Intermittent:
                StartWipers();
                break;
            default:
                StartWipers();
                break;
        }
    }

    /// <summary>Advances the wiper state machine for one physics step.</summary>
    public void Update(VehicleCommandState commands, float dt) {
        if (!IsVehicleAlive() || dt <= 0f) {
            return;
        }

        if (commands != null && commands.WiperCycle) {
            SetMode(NextMode(Mode));
        }

        if (Mode == WiperMode.Off) {
            return;
        }

        // The vehicle may bind its .pma after the systems were created (VehicleLoader attaches the
        // animations right after the controller enters the tree); pick them up on the next step.
        if (!_running && IsWiping) {
            StartWipers();
        }

        if (Mode != WiperMode.Intermittent) {
            return;
        }

        float sweepSeconds = ResolveSweepSeconds();
        if (_intermittentSweeping) {
            _intermittentTimer += dt;
            if (_intermittentTimer >= sweepSeconds) {
                _intermittentSweeping = false;
                _intermittentTimer = IntermittentPauseSeconds;
                StopWipers();
            }
        } else {
            _intermittentTimer -= dt;
            if (_intermittentTimer <= 0f) {
                _intermittentSweeping = true;
                _intermittentTimer = 0f;
                StartWipers();
            }
        }
    }

    /// <summary>Stops the wipers when the owner no longer needs them (e.g. vehicle despawn).</summary>
    public void Shutdown() {
        Mode = WiperMode.Off;
        _intermittentSweeping = false;
        _intermittentTimer = 0f;
        StopWipers();
        ResetSpeedScale();
    }

    private void StartWipers() {
        if (!IsVehicleAlive()) {
            return;
        }

        if (!VehicleAnimationSet.StartWipers(_vehicle.Animations)) {
            _running = false;
            return;
        }

        _running = true;
        ApplySpeedScale(AnimationSpeedScale);
    }

    private void StopWipers() {
        _running = false;
        if (IsVehicleAlive()) {
            VehicleAnimationSet.StopWipers(_vehicle.Animations);
        }
    }

    private void ResetSpeedScale() => ApplySpeedScale(1f);

    private void ApplySpeedScale(float scale) {
        if (!IsVehicleAlive()) {
            return;
        }

        PmaAnimationPlayer? player = _vehicle.Animations?.Get(VehicleAnimationSet.WipersKey);
        if (player != null && GodotObject.IsInstanceValid(player.Player)) {
            player.Player.SpeedScale = scale;
        }
    }

    private float ResolveSweepSeconds() {
        if (IsVehicleAlive()) {
            PmaAnimationPlayer? player = _vehicle.Animations?.Get(VehicleAnimationSet.WipersKey);
            if (player != null) {
                return Mathf.Max(player.Pma.Duration / Mathf.Max(AnimationSpeedScale, 0.01f), MinSweepSeconds);
            }
        }

        return FallbackSweepSeconds;
    }

    private bool IsVehicleAlive() => _vehicle != null && GodotObject.IsInstanceValid(_vehicle);
}
