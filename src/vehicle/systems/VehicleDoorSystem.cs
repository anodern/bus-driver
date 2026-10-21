using Godot;

namespace BusDriver.Vehicle;

/// <summary>Door state machine states. The state is authoritative for gameplay; the visual result
/// (PMA animation) only follows it.</summary>
public enum DoorState {
    Closed,
    Opening,
    Open,
    Closing,
}

/// <summary>
/// Service-door state machine with operational interlocks: the doors may only be opened when the
/// vehicle is (nearly) stopped and the parking brake is applied, and the vehicle may not drive away
/// with the doors open (<see cref="CanDriveAway"/>/<see cref="IsOpenOrMoving"/> are the queries
/// gameplay uses for that rule).
///
/// <para><b>Visual binding.</b> When the vehicle declares the <c>door_open</c> / <c>door_close</c>
/// PMA animations they are played as one-shot clips and their declared duration drives the
/// <see cref="OpenFraction"/> ramp. When a clip is missing the ramp falls back to a fixed
/// <see cref="FallbackDurationSeconds"/> timer, so the state machine behaves identically on a
/// vehicle without an animated model (that is the normal case for the code-built test presets).
/// Closing can reuse <c>door_open</c> played backwards when only the opening clip exists.</para>
///
/// <para><b>Driving-away interlock.</b> <see cref="VehicleController"/> is not modified by this
/// system (it only calls <see cref="Update"/>), so the "do not drive away with the doors open" rule
/// is exposed rather than silently enforced: gameplay/scenes should check
/// <see cref="CanDriveAway"/>/<see cref="IsOpenOrMoving"/> or route the throttle through
/// <see cref="ClampThrottle"/> before handing it to the powertrain.</para>
///
/// <para><see cref="VehicleController"/> creates one instance per vehicle and calls
/// <see cref="Update"/> every physics step; <see cref="TryOpen"/>/<see cref="TryClose"/> are the
/// direct entry points for gameplay, scripts and tests.</para>
///
/// <para><b>Debug mode.</b> <see cref="InterlockDisabled"/> removes both operational rules (used by
/// <see cref="VehicleController.DebugNoDoorInterlock"/> / <c>BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1</c>):
/// the doors may be opened while moving and open doors no longer block the throttle.</para>
/// </summary>
public sealed class VehicleDoorSystem {
    /// <summary>Seconds the doors take to open/close when the vehicle declares no PMA animation.</summary>
    public const float FallbackDurationSeconds = 1.0f;

    /// <summary>Lower clamp for an animation-declared duration (guards malformed .pma headers).</summary>
    private const float MinAnimationDurationSeconds = 0.2f;

    /// <summary>Longitudinal speed below which the vehicle counts as stopped for the interlock (m/s).</summary>
    public const float StoppedSpeedMs = 0.5f;

    private readonly VehicleController _vehicle;

    /// <summary>Clip currently driving the visual (null when the fallback timer is used).</summary>
    private string? _activeAnimationKey;

    /// <summary>True when the active clip was started through the animation binding.</summary>
    private bool _animationDriven;

    /// <summary>Duration of the current opening/closing ramp in seconds.</summary>
    private float _duration = FallbackDurationSeconds;

    public VehicleDoorSystem(VehicleController vehicle) {
        _vehicle = vehicle;
    }

    /// <summary>Current door state.</summary>
    public DoorState State { get; private set; } = DoorState.Closed;

    /// <summary>0 = fully closed, 1 = fully open (drives the HUD indicator).</summary>
    public float OpenFraction { get; private set; }

    /// <summary>Duration of the last/current opening or closing ramp, seconds.</summary>
    public float DurationSeconds => _duration;

    /// <summary>
    /// Debug mode: when true the operational interlocks are bypassed — the doors can be opened while
    /// moving and without the parking brake, and <see cref="CanDriveAway"/> / <see cref="ClampThrottle"/>
    /// stop blocking driving with the doors open.
    /// </summary>
    public bool InterlockDisabled { get; set; }

    /// <summary>
    /// True when the vehicle is slow enough and the parking brake is applied to allow opening:
    /// |forward speed| &lt; <see cref="StoppedSpeedMs"/> and (handbrake held or spring parking
    /// brake engaged). Always true in debug mode (<see cref="InterlockDisabled"/>).
    /// </summary>
    public bool CanOpen {
        get {
            if (!IsVehicleAlive()) {
                return false;
            }

            if (InterlockDisabled) {
                return true;
            }

            bool stopped = Mathf.Abs(_vehicle.ForwardSpeed) < StoppedSpeedMs
                && _vehicle.SpeedKmh < StoppedSpeedMs * 3.6f;
            bool brakeHeld = _vehicle.Input.Handbrake > 0.5f || _vehicle.Aids.ParkingBrakeEngaged;
            return stopped && brakeHeld;
        }
    }

    /// <summary>True when a closing request is meaningful (doors are not already closed).</summary>
    public bool CanClose => State != DoorState.Closed;

    /// <summary>
    /// True while the doors are not fully closed (opening / open / closing). Gameplay must keep the
    /// vehicle stationary while this is true — "do not drive away before the doors are closed".
    /// </summary>
    public bool IsOpenOrMoving => State != DoorState.Closed;

    /// <summary>True only when the doors are fully closed (or the interlock is disabled in debug mode),
    /// i.e. the vehicle may start moving.</summary>
    public bool CanDriveAway => State == DoorState.Closed || InterlockDisabled;

    /// <summary>Why the last <see cref="TryOpen"/> was rejected (empty when it succeeded).</summary>
    public string LastDeniedReason { get; private set; } = "";

    /// <summary>True when the vehicle declares a <c>door_open</c> PMA clip.</summary>
    public bool HasOpenAnimation => IsBound(VehicleAnimationSet.DoorOpenKey);

    /// <summary>True when the vehicle declares a <c>door_close</c> PMA clip.</summary>
    public bool HasCloseAnimation => IsBound(VehicleAnimationSet.DoorCloseKey);

    /// <summary>True when the current ramp is driven by an animation clip (false = fallback timer).</summary>
    public bool IsAnimationDriven => _animationDriven;

    /// <summary>Human-readable status for the debug HUD.</summary>
    public string StatusLine => (State switch {
        DoorState.Closed => "Closed",
        DoorState.Opening => $"Opening {OpenFraction * 100f:0}%",
        DoorState.Open => "Open",
        _ => $"Closing {OpenFraction * 100f:0}%",
    }) + (InterlockDisabled ? " [debug: no interlock]" : "");

    /// <summary>
    /// Requests opening. Returns false (and sets <see cref="LastDeniedReason"/>) when the interlock
    /// rejects the request or the doors are already opening/open.
    /// </summary>
    public bool TryOpen() {
        if (!IsVehicleAlive()) {
            LastDeniedReason = "No vehicle";
            return false;
        }

        if (State is DoorState.Opening or DoorState.Open) {
            LastDeniedReason = "Doors already open";
            return false;
        }

        if (!CanOpen) {
            bool stopped = Mathf.Abs(_vehicle.ForwardSpeed) < StoppedSpeedMs
                && _vehicle.SpeedKmh < StoppedSpeedMs * 3.6f;
            LastDeniedReason = stopped ? "Apply the parking brake" : "Vehicle must be stopped";
            return false;
        }

        LastDeniedReason = "";
        BeginMove(opening: true);
        return true;
    }

    /// <summary>
    /// Requests closing. Closing is always allowed (safety: a bus must be able to shut its doors
    /// at any time). Returns false when the doors are already closed or closing.
    /// </summary>
    public bool TryClose() {
        if (!IsVehicleAlive()) {
            LastDeniedReason = "No vehicle";
            return false;
        }

        if (State is DoorState.Closed or DoorState.Closing) {
            return false;
        }

        LastDeniedReason = "";
        BeginMove(opening: false);
        return true;
    }

    /// <summary>Instantly snaps the doors fully open or fully closed (spawn/teleport/reset), no animation.</summary>
    public void Snap(bool fullyOpen) {
        State = fullyOpen ? DoorState.Open : DoorState.Closed;
        OpenFraction = fullyOpen ? 1f : 0f;
        StopActiveAnimation(fullyOpen);
        _duration = FallbackDurationSeconds;
        LastDeniedReason = "";
    }

    /// <summary>Resets to the fully closed state (used when a test re-spawns/teleports the vehicle).</summary>
    public void Reset() => Snap(fullyOpen: false);

    /// <summary>
    /// Gameplay helper for the "no driving with the doors open" interlock: pass the throttle the
    /// driver commanded and get the throttle the vehicle should actually receive.
    /// </summary>
    public float ClampThrottle(float throttle) => IsOpenOrMoving && !InterlockDisabled ? 0f : throttle;

    /// <summary>Advances the door state machine for one physics step.</summary>
    public void Update(VehicleInputState input, VehicleCommandState commands, float dt) {
        if (!IsVehicleAlive() || dt <= 0f) {
            return;
        }

        if (commands != null && commands.DoorToggle) {
            // Toggle semantics: closed/closing -> open (interlock checked); opening/open -> close.
            if (State is DoorState.Closed or DoorState.Closing) {
                TryOpen();
            } else {
                TryClose();
            }
        }

        Advance(dt);
    }

    /// <summary>Advances <see cref="OpenFraction"/> along the current ramp and fires completion.</summary>
    private void Advance(float dt) {
        if (State is not (DoorState.Opening or DoorState.Closing)) {
            return;
        }

        float rate = 1f / Mathf.Max(_duration, MinAnimationDurationSeconds);
        float step = dt * rate;

        if (State == DoorState.Opening) {
            OpenFraction = Mathf.Min(1f, OpenFraction + step);
            if (OpenFraction >= 1f - 1e-5f) {
                OpenFraction = 1f;
                State = DoorState.Open;
                StopActiveAnimation(targetOpen: true);
            }
        } else {
            OpenFraction = Mathf.Max(0f, OpenFraction - step);
            if (OpenFraction <= 1e-5f) {
                OpenFraction = 0f;
                State = DoorState.Closed;
                StopActiveAnimation(targetOpen: false);
            }
        }
    }

    /// <summary>Starts an opening or closing ramp and binds the matching PMA clip when available.</summary>
    private void BeginMove(bool opening) {
        State = opening ? DoorState.Opening : DoorState.Closing;
        _activeAnimationKey = opening
            ? VehicleAnimationSet.DoorOpenKey
            : VehicleAnimationSet.DoorCloseKey;
        _duration = ResolveDuration(opening);
        _animationDriven = StartAnimation(opening);
    }

    /// <summary>
    /// Plays the clip for this direction and seeks it to the current door position, so reversing
    /// mid-ramp does not jump the visual back to the fully-open/closed pose.
    /// Returns false when no clip is bound (the caller keeps the timer ramp).
    /// </summary>
    private bool StartAnimation(bool opening) {
        VehicleAnimationSet.Result? animations = _vehicle.Animations;
        if (animations == null) {
            return false;
        }

        PmaAnimationPlayer? player = animations.Get(_activeAnimationKey ?? "");
        bool started = false;

        if (player != null && GodotObject.IsInstanceValid(player.Player)) {
            started = VehicleAnimationSet.Play(animations, _activeAnimationKey ?? "");
        }

        // Fallback: when the requested direction has no clip, play the opposite clip backwards
        // (a "door_open" clip reversed is a valid closing animation and vice versa).
        if (!started) {
            string oppositeKey = opening
                ? VehicleAnimationSet.DoorCloseKey
                : VehicleAnimationSet.DoorOpenKey;
            PmaAnimationPlayer? opposite = animations.Get(oppositeKey);
            if (opposite != null && GodotObject.IsInstanceValid(opposite.Player)) {
                opposite.Player.PlayBackwards(PmaAnimationPlayer.AnimationName);
                _activeAnimationKey = oppositeKey;
                player = opposite;
                started = true;
            }
        }

        if (!started || player == null || !GodotObject.IsInstanceValid(player.Player)) {
            return false;
        }

        // Sync the clip to the current openness (avoid a pose pop when reversing mid-ramp).
        // door_open runs closed -> open (position == fraction); door_close runs open -> closed
        // (position == 1 - fraction), whether it is played forwards or backwards.
        if (OpenFraction > 1e-3f && OpenFraction < 1f - 1e-3f && _duration > 1e-3f) {
            double seconds = (_activeAnimationKey == VehicleAnimationSet.DoorOpenKey
                ? OpenFraction
                : 1f - OpenFraction) * _duration;
            player.Player.Seek(seconds, true);
        }

        return true;
    }

    /// <summary>
    /// Stops the active clip at the pose that matches the door state and clears the visual binding.
    /// <para>Godot's <c>AnimationPlayer.Stop()</c> defaults to <c>keep_state: false</c>, which rewinds
    /// every animated property to its pre-animation value — that is what made the doors snap back shut
    /// the instant the ramp completed (the clip finished, nothing was left holding the pose). We apply
    /// the exact end frame through the PMA rig and then stop with <c>keep_state: true</c>.</para>
    /// </summary>
    private void StopActiveAnimation(bool targetOpen) {
        if (!_animationDriven) {
            _activeAnimationKey = null;
            return;
        }

        if (IsVehicleAlive()) {
            PmaAnimationPlayer? player = _vehicle.Animations?.Get(_activeAnimationKey ?? "");
            if (player != null && GodotObject.IsInstanceValid(player.Player)) {
                player.ApplyFrame(ResolveEndFrame(player, targetOpen));
                player.Player.Stop(true);
                _animationDriven = false;
                _activeAnimationKey = null;
                return;
            }

            VehicleAnimationSet.Stop(_vehicle.Animations, _activeAnimationKey ?? "", keepState: true);
        }

        _animationDriven = false;
        _activeAnimationKey = null;
    }

    /// <summary>Frame of the active clip that shows the requested door state (open / closed).</summary>
    private int ResolveEndFrame(PmaAnimationPlayer player, bool open) {
        int lastFrame = Math.Max(0, (int)player.Pma.Frames - 1);
        bool openingClip = _activeAnimationKey == VehicleAnimationSet.DoorOpenKey;
        if (openingClip) {
            // door_open runs closed -> open.
            return open ? lastFrame : 0;
        }

        // door_close runs open -> closed.
        return open ? 0 : lastFrame;
    }

    /// <summary>
    /// Resolves the ramp duration from the clip bound for this direction (opening falls back to the
    /// close clip played backwards, and vice versa), or <see cref="FallbackDurationSeconds"/>.
    /// </summary>
    private float ResolveDuration(bool opening) {
        PmaAnimationPlayer? player = opening
            ? _vehicle.Animations?.Get(VehicleAnimationSet.DoorOpenKey)
            : _vehicle.Animations?.Get(VehicleAnimationSet.DoorCloseKey);

        // Same fallback as StartAnimation: the opposite clip driven backwards has the same length.
        if (player == null) {
            player = opening
                ? _vehicle.Animations?.Get(VehicleAnimationSet.DoorCloseKey)
                : _vehicle.Animations?.Get(VehicleAnimationSet.DoorOpenKey);
        }

        if (player == null) {
            return FallbackDurationSeconds;
        }

        return Mathf.Max(player.Pma.Duration, MinAnimationDurationSeconds);
    }

    private bool IsBound(string key) =>
        IsVehicleAlive() && VehicleAnimationSet.IsBound(_vehicle.Animations, key);

    private bool IsVehicleAlive() => _vehicle != null && GodotObject.IsInstanceValid(_vehicle);
}
