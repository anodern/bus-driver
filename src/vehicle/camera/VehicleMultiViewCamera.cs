using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Multi-mode vehicle camera for dev/test scenes: cockpit, orbit, rear follow, bumper, and free debug fly.
/// </summary>
public partial class VehicleMultiViewCamera : Camera3D {
    public VehicleController Target;
    public VehicleCameraProfile Profile;

    public VehicleCameraMode Mode { get; private set; } = VehicleCameraMode.Orbit;

    [Export] public Vector3 CockpitLocalPosition = new(0.7f, 1.5f, 2.0f);
    [Export] public Vector3 CockpitLocalRotationDegrees = Vector3.Zero;
    [Export] public float DefaultFov = 75f;
    [Export] public float MinFov = 40f;
    [Export] public float MaxFov = 90f;
    [Export] public float Damping = 4f;
    [Export] public float OrbitZoomSpeed = 0.5f;
    [Export] public float FollowZoomSpeed = 0.5f;
    [Export] public float FovZoomSpeed = 2f;
    [Export] public float MouseSensitivity = 0.002f;
    [Export] public float OrbitMouseSensitivity = 0.006f;
    [Export] public bool InvertOrbitHorizontal = true;
    [Export] public bool InvertOrbitVertical;
    [Export] public float MinOrbitDistance = 0.6f;
    [Export] public float MaxOrbitDistance = 40f;
    [Export] public float MinFollowDistance = 4f;
    [Export] public float MaxFollowDistance = 40f;

    [Export] public float FreeMoveSpeed = 8f;
    [Export] public float FreeFastMoveMultiplier = 4f;
    [Export] public float FreeScrollSpeed = 2f;
    [Export] public float FreePanSensitivity = 0.002f;

    /// <summary>First-person look limits (cockpit/bumper): negative = look down, positive = look up.</summary>
    const float FirstPersonPitchMin = -1.553343f; // -89°
    const float FirstPersonPitchMax = 0.349066f;  // +20°

    /// <summary>
    /// Orbit elevation limits, measured from the pivot as camera height: 0 = level with the pivot,
    /// +90° = straight above it (top-down view). The old port reused the first-person looking limits
    /// here, which capped the top-down angle at 20° (camera barely above the bus) and let the camera
    /// dive 89° below the pivot, i.e. under the map. <see cref="OrbitPitchMax"/> stops just short of
    /// 90° because <c>LookAt(pivot, Vector3.Up)</c> degenerates when the view direction is vertical.
    /// </summary>
    const float OrbitPitchMin = -0.785398f; // -45°: lowest elevation while zoomed in
    const float OrbitPitchMax = 1.553343f;  // +89°: near top-down

    /// <summary>Height above the vehicle origin the orbit camera keeps when it swings low.</summary>
    const float OrbitGroundClearance = 0.5f;

    float _cockpitYaw;
    float _cockpitPitch;
    float _bumperYaw;
    float _bumperPitch;
    float _orbitYaw;
    float _orbitPitch = 0.35f; // spawn view ~20° above the pivot (the old default sat 20° *below* it)
    float _orbitDistance = 10f;
    float _orbitDistanceTarget = 10f;
    float _followDistance = 12f;
    float _followDistanceTarget = 12f;
    float _siiViewBlend;
    float _siiViewBlendTarget;
    bool _orbitRotating;

    bool _freeRotating;
    bool _freePanning;
    bool _freeOrbiting;
    float _freeViewDistance = 10f;
    Vector3 _freeOrbitPivot;
    bool _freeHasOrbitPivot;

    public override void _Ready() {
        Current = true;
        Fov = DefaultFov;
        Profile ??= Target?.CameraProfile ?? new VehicleCameraProfile();
        ResetDistancesFromVehicle();
        UpdateMouseMode();
        SnapToTarget();
    }

    /// <summary>
    /// Places the camera at its target immediately instead of waiting for the first <c>_Process</c>.
    ///
    /// <para>Scenes attach the streaming camera and start streamed loading right after adding it; the
    /// chunk manager samples <c>Camera3D.GlobalPosition</c> on its first pass. A camera still at the
    /// node origin (0,0,0) would make that pass center on the origin, unload the preloaded spawn
    /// chunk and let the already spawned vehicle free-fall through the map until it streams back in
    /// (slow first frames can push it below the terrain, which then never catches it).</para>
    /// </summary>
    public void SnapToTarget() {
        if (Target == null || !IsInsideTree()) {
            return;
        }

        UpdateCamera(10f);
    }

    public override void _Process(double delta) {
        UpdateCamera((float)delta);
    }

    void UpdateCamera(float dt) {
        if (Target == null) {
            return;
        }

        switch (Mode) {
            case VehicleCameraMode.Cockpit:
                UpdateCockpitCamera();
                break;
            case VehicleCameraMode.Bumper:
                UpdateBumperCamera();
                break;
            case VehicleCameraMode.Orbit:
                UpdateOrbitCamera(dt);
                break;
            case VehicleCameraMode.RearFollow:
                UpdateRearFollowCamera(dt);
                break;
            case VehicleCameraMode.Front:
                UpdateSiiBehindViewCamera(Profile?.Front, dt);
                break;
            case VehicleCameraMode.Door:
                UpdateSiiBehindViewCamera(Profile?.Door, dt);
                break;
            case VehicleCameraMode.Start:
                UpdateSiiBehindViewCamera(Profile?.Start, dt);
                break;
            case VehicleCameraMode.Free:
                UpdateFreeCamera(dt);
                break;
        }
    }

    public override void _UnhandledInput(InputEvent @event) {
        if (@event.IsActionPressed("camera_first")) {
            SetMode(VehicleCameraMode.Cockpit);
        } else if (@event.IsActionPressed("camera_orbit")) {
            SetMode(VehicleCameraMode.Orbit);
        } else if (@event.IsActionPressed("camera_follow")) {
            SetMode(VehicleCameraMode.RearFollow);
        } else if (@event.IsActionPressed("camera_bumper")) {
            SetMode(VehicleCameraMode.Bumper);
        } else if (@event.IsActionPressed("camera_front")) {
            SetMode(VehicleCameraMode.Front);
        } else if (@event.IsActionPressed("camera_door")) {
            SetMode(VehicleCameraMode.Door);
        } else if (@event.IsActionPressed("camera_start")) {
            SetMode(VehicleCameraMode.Start);
        } else if (@event.IsActionPressed("camera_free")) {
            SetMode(VehicleCameraMode.Free);
        }

        switch (Mode) {
            case VehicleCameraMode.Cockpit:
            case VehicleCameraMode.Bumper:
                HandleFirstPersonInput(@event);
                break;
            case VehicleCameraMode.Orbit:
                HandleOrbitInput(@event);
                break;
            case VehicleCameraMode.RearFollow:
            case VehicleCameraMode.Front:
            case VehicleCameraMode.Door:
            case VehicleCameraMode.Start:
                HandleFollowInput(@event);
                break;
            case VehicleCameraMode.Free:
                HandleFreeInput(@event);
                break;
        }

        if (@event.IsActionPressed("ui_cancel")
            && Mode is VehicleCameraMode.Cockpit or VehicleCameraMode.Bumper) {
            Input.MouseMode = Input.MouseModeEnum.Visible;
        }
    }

    public void SetMode(VehicleCameraMode mode) {
        if (Mode == mode) {
            return;
        }

        Mode = mode;
        if (mode == VehicleCameraMode.Free) {
            _freeViewDistance = 10f;
            _freeHasOrbitPivot = false;
        } else if (mode is VehicleCameraMode.Front or VehicleCameraMode.Door or VehicleCameraMode.Start) {
            ResetSiiViewBlend();
        }

        LogCameraModeSwitch(mode);
        UpdateMouseMode();
    }

    public string GetModeLabel() => Mode switch {
        VehicleCameraMode.Cockpit => "Cockpit",
        VehicleCameraMode.Orbit => "Orbit",
        VehicleCameraMode.RearFollow => "RearFollow",
        VehicleCameraMode.Bumper => "Bumper",
        VehicleCameraMode.Front => "Front",
        VehicleCameraMode.Door => "Door",
        VehicleCameraMode.Start => "Start",
        VehicleCameraMode.Free => "Free",
        _ => Mode.ToString(),
    };

    public string GetProfileStatusLine() {
        Profile ??= Target?.CameraProfile;
        if (Profile == null) {
            return "SII: none";
        }

        return
            $"SII cabin:{Mark(Profile.Cabin != null)} orbit:{Mark(Profile.Orbit != null)} " +
            $"bumper:{Mark(Profile.Bumper != null)} behind:{Mark(Profile.Behind != null)} " +
            $"front:{Mark(Profile.Front != null)} door:{Mark(Profile.Door != null)} start:{Mark(Profile.Start != null)}";
    }

    static string Mark(bool loaded) => loaded ? "Y" : "N";

    void ResetDistancesFromVehicle() {
        if (Target == null) {
            return;
        }

        float length = VehicleCameraBounds.GetVehicleLength(Target);
        _orbitDistanceTarget = Profile?.Orbit?.FarDistance > 0f
            ? Profile.Orbit.FarDistance
            : Profile?.Behind?.FarDistance > 0f
                ? Profile.Behind.FarDistance
                : length * 0.75f + 6f;
        _followDistanceTarget = Profile?.Behind?.CloseDistance > 0f
            ? Profile.Behind.CloseDistance
            : length * 0.5f + 8f;

        _orbitDistanceTarget = Mathf.Clamp(_orbitDistanceTarget, MinOrbitDistance, MaxOrbitDistance);
        _followDistanceTarget = Mathf.Clamp(_followDistanceTarget, MinFollowDistance, MaxFollowDistance);
        _orbitDistance = _orbitDistanceTarget;
        _followDistance = _followDistanceTarget;
    }

    void UpdateCockpitCamera() {
        Vector3 localPos = CockpitLocalPosition;
        Vector3 localRotDeg = CockpitLocalRotationDegrees;

        if (Profile?.Cabin?.AnchorPosition is Vector3 cabinPos) {
            localPos = cabinPos;
        }

        ApplyFirstPersonTransform(localPos, localRotDeg, _cockpitYaw, _cockpitPitch);
    }

    void UpdateBumperCamera() {
        Vector3 localPos;
        Vector3 localRotDeg;

        if (Profile?.Bumper != null) {
            SiiPlacement bumper = Profile.Bumper.Value;
            localPos = bumper.Position;
            localRotDeg = bumper.HasRotation
                ? bumper.Rotation.GetEuler() * (180f / Mathf.Pi)
                : Vector3.Zero;
        } else if (VehicleCameraBounds.TryGetLocalBounds(Target, out Aabb bounds)) {
            localPos = new Vector3(0f, bounds.Position.Y + bounds.Size.Y * 0.12f, bounds.End.Z - 0.25f);
            localRotDeg = Vector3.Zero;
        } else {
            localPos = new Vector3(0f, 0.6f, 4.5f);
            localRotDeg = Vector3.Zero;
        }

        ApplyFirstPersonTransform(localPos, localRotDeg, _bumperYaw, _bumperPitch);
    }

    void ApplyFirstPersonTransform(Vector3 localPos, Vector3 localRotDeg, float yaw, float pitch) {
        Transform3D vehicleTransform = Target.GlobalTransform;
        Vector3 worldPos = vehicleTransform.Origin + vehicleTransform.Basis * localPos;
        Basis baseBasis = vehicleTransform.Basis * Basis.FromEuler(localRotDeg * (Mathf.Pi / 180f));
        Vector3 up = vehicleTransform.Basis.Y.Normalized();
        Basis yawed = baseBasis.Rotated(up, yaw);
        Basis finalBasis = yawed.Rotated(yawed.X.Normalized(), pitch);

        GlobalPosition = worldPos;
        GlobalBasis = finalBasis;
    }

    void UpdateOrbitCamera(float delta) {
        Vector3 pivotWorld = Target.GlobalTransform * VehicleCameraBounds.GetOrbitPivotLocal(Target);
        float blend = 1f - Mathf.Exp(-Damping * delta);
        _orbitDistance = Mathf.Lerp(_orbitDistance, _orbitDistanceTarget, blend);
        _orbitPitch = Mathf.Clamp(_orbitPitch, GroundedOrbitPitchMin(pivotWorld), OrbitPitchMax);

        Vector3 direction = new(
            Mathf.Sin(_orbitYaw) * Mathf.Cos(_orbitPitch),
            Mathf.Sin(_orbitPitch),
            Mathf.Cos(_orbitYaw) * Mathf.Cos(_orbitPitch));
        GlobalPosition = pivotWorld + direction * _orbitDistance;
        LookAt(pivotWorld, Vector3.Up);
    }

    /// <summary>
    /// Lowest orbit pitch that keeps the camera above the ground under the vehicle. The static
    /// <see cref="OrbitPitchMin"/> lets the camera dip below the pivot when zoomed in; at large orbit
    /// distances the same angle would put it under the map, so this floor rises with the distance.
    /// The vehicle origin sits at its wheel-rest height on the ground
    /// (<see cref="VehicleSpawnHelper.ComputeRestBodyY(VehicleController, float)"/>), so it is a good
    /// ground reference.
    /// </summary>
    float GroundedOrbitPitchMin(Vector3 pivotWorld) {
        float groundY = Target.GlobalPosition.Y + OrbitGroundClearance;
        float sinMin = Mathf.Clamp(
            (groundY - pivotWorld.Y) / Mathf.Max(_orbitDistance, 0.01f),
            -1f,
            1f);
        return Mathf.Clamp(Mathf.Asin(sinMin), OrbitPitchMin, OrbitPitchMax);
    }

    void UpdateRearFollowCamera(float delta) {
        Transform3D vehicleTransform = Target.GlobalTransform;
        Vector3 pivotWorld = vehicleTransform * VehicleCameraBounds.GetOrbitPivotLocal(Target);
        float blend = 1f - Mathf.Exp(-Damping * delta);
        _followDistance = Mathf.Lerp(_followDistance, _followDistanceTarget, blend);

        Vector3 localOffset = Profile?.Behind?.Close?.Position ?? Vector3.Zero;
        float height = localOffset.Y > 0f ? localOffset.Y : VehicleCameraBounds.GetVehicleLength(Target) * 0.15f + 4f;
        Vector3 desired = pivotWorld + vehicleTransform.Basis * new Vector3(localOffset.X, height, -_followDistance);
        GlobalPosition = GlobalPosition.Lerp(desired, blend);
        LookAt(pivotWorld, Vector3.Up);
    }

    void UpdateSiiBehindViewCamera(BehindCameraData? data, float delta) {
        Transform3D vehicleTransform = Target.GlobalTransform;
        Vector3 pivotWorld = vehicleTransform * VehicleCameraBounds.GetOrbitPivotLocal(Target);
        float blend = 1f - Mathf.Exp(-Damping * delta);
        _siiViewBlend = Mathf.Lerp(_siiViewBlend, _siiViewBlendTarget, blend);

        Vector3 localOffset = data != null
            ? data.ResolveViewPosition(_siiViewBlend)
            : new Vector3(0f, 3f, -8f);

        Vector3 desired = vehicleTransform.Origin + vehicleTransform.Basis * localOffset;
        GlobalPosition = GlobalPosition.Lerp(desired, blend);

        if (data?.HasDirectionClose == true) {
            Vector3 lookTarget = GlobalPosition + vehicleTransform.Basis * data.DirectionClose * 10f;
            LookAt(lookTarget, Vector3.Up);
        } else {
            LookAt(pivotWorld, Vector3.Up);
        }
    }

    void LogCameraModeSwitch(VehicleCameraMode mode) {
        Profile ??= Target?.CameraProfile;
        GD.Print($"[VehicleCamera] Switch -> {GetModeLabel()} ({mode})");

        switch (mode) {
            case VehicleCameraMode.Cockpit:
                if (Profile?.Cabin != null) {
                    Profile.Cabin.LogToConsole("active/cabin");
                    if (Profile.Cabin.AnchorPosition is Vector3 pos) {
                        GD.Print($"[VehicleCamera]   cockpit anchor=({pos.X:F3}, {pos.Y:F3}, {pos.Z:F3}) fallbackExport=({CockpitLocalPosition.X:F3}, {CockpitLocalPosition.Y:F3}, {CockpitLocalPosition.Z:F3})");
                    }
                } else {
                    GD.Print($"[VehicleCamera]   cockpit export=({CockpitLocalPosition.X:F3}, {CockpitLocalPosition.Y:F3}, {CockpitLocalPosition.Z:F3})");
                }
                break;
            case VehicleCameraMode.Orbit:
                Profile?.Orbit?.LogToConsole("active/orbit");
                GD.Print($"[VehicleCamera]   orbit distance={_orbitDistanceTarget:F2} (behind fallback if orbit missing)");
                break;
            case VehicleCameraMode.RearFollow:
                Profile?.Behind?.LogToConsole("active/behind");
                GD.Print($"[VehicleCamera]   follow distance={_followDistanceTarget:F2}");
                break;
            case VehicleCameraMode.Bumper:
                if (Profile?.Bumper != null) {
                    Vector3 p = Profile.Bumper.Value.Position;
                    GD.Print($"[VehicleCamera]   bumper=({p.X:F3}, {p.Y:F3}, {p.Z:F3})");
                } else {
                    GD.Print("[VehicleCamera]   bumper: (missing, using AABB fallback)");
                }
                break;
            case VehicleCameraMode.Front:
            case VehicleCameraMode.Door:
            case VehicleCameraMode.Start:
                BehindCameraData? active = ResolveBehindData(mode);
                active?.LogToConsole($"active/{GetModeLabel().ToLowerInvariant()}");
                Vector3 viewPos = active?.ResolveViewPosition(_siiViewBlend) ?? new Vector3(0f, 3f, -8f);
                GD.Print(
                    $"[VehicleCamera]   viewBlend={_siiViewBlend:F2} localPos=({viewPos.X:F3}, {viewPos.Y:F3}, {viewPos.Z:F3}) " +
                    $"sameRefAsOtherModes={IsDuplicateBehindData(mode)}");
                break;
            case VehicleCameraMode.Free:
                GD.Print("[VehicleCamera]   free fly");
                break;
        }
    }

    bool IsDuplicateBehindData(VehicleCameraMode mode) {
        BehindCameraData? current = ResolveBehindData(mode);
        if (current == null) {
            return false;
        }

        foreach (VehicleCameraMode other in new[] { VehicleCameraMode.Front, VehicleCameraMode.Door, VehicleCameraMode.Start }) {
            if (other == mode) {
                continue;
            }

            BehindCameraData? otherData = ResolveBehindData(other);
            if (otherData == null) {
                continue;
            }

            if (!string.IsNullOrEmpty(current.SourceUnitName)
                && current.SourceUnitName == otherData.SourceUnitName) {
                return true;
            }

            Vector3 a = current.ResolveViewPosition(0f);
            Vector3 b = otherData.ResolveViewPosition(0f);
            if (a.DistanceSquaredTo(b) < 1e-4f) {
                return true;
            }
        }

        return false;
    }

    BehindCameraData? ResolveBehindData(VehicleCameraMode mode) => mode switch {
        VehicleCameraMode.Front => Profile?.Front,
        VehicleCameraMode.Door => Profile?.Door,
        VehicleCameraMode.Start => Profile?.Start,
        _ => null,
    };

    void ResetSiiViewBlend() {
        _siiViewBlendTarget = 0f;
        _siiViewBlend = 0f;
    }

    void UpdateFreeCamera(float delta) {
        if (!_freeRotating) {
            return;
        }

        Vector3 direction = Vector3.Zero;
        if (Input.IsKeyPressed(Key.W)) {
            direction -= GlobalBasis.Z;
        }
        if (Input.IsKeyPressed(Key.S)) {
            direction += GlobalBasis.Z;
        }
        if (Input.IsKeyPressed(Key.A)) {
            direction -= GlobalBasis.X;
        }
        if (Input.IsKeyPressed(Key.D)) {
            direction += GlobalBasis.X;
        }
        if (Input.IsKeyPressed(Key.Q)) {
            direction -= GlobalBasis.Y;
        }
        if (Input.IsKeyPressed(Key.E)) {
            direction += GlobalBasis.Y;
        }

        if (direction == Vector3.Zero) {
            return;
        }

        float speed = Input.IsKeyPressed(Key.Shift) ? FreeMoveSpeed * FreeFastMoveMultiplier : FreeMoveSpeed;
        GlobalPosition += direction.Normalized() * speed * delta;
    }

    void HandleFirstPersonInput(InputEvent @event) {
        if (@event is InputEventMouseMotion motion) {
            if (Mode == VehicleCameraMode.Cockpit) {
                _cockpitYaw -= motion.Relative.X * MouseSensitivity;
                _cockpitPitch = Mathf.Clamp(_cockpitPitch - motion.Relative.Y * MouseSensitivity, FirstPersonPitchMin, FirstPersonPitchMax);
            } else {
                _bumperYaw -= motion.Relative.X * MouseSensitivity;
                _bumperPitch = Mathf.Clamp(_bumperPitch - motion.Relative.Y * MouseSensitivity, FirstPersonPitchMin, FirstPersonPitchMax);
            }
        } else if (@event is InputEventMouseButton { Pressed: true } button) {
            float scrollSign = button.ButtonIndex switch {
                MouseButton.WheelUp => 1f,
                MouseButton.WheelDown => -1f,
                _ => 0f,
            };
            if (scrollSign != 0f) {
                Fov = Mathf.Clamp(Fov - scrollSign * FovZoomSpeed * button.Factor, MinFov, MaxFov);
            }
        }
    }

    void HandleOrbitInput(InputEvent @event) {
        if (@event is InputEventMouseButton button) {
            if (button.ButtonIndex == MouseButton.Right) {
                _orbitRotating = button.Pressed;
                UpdateMouseMode();
            } else if (button.Pressed) {
                if (button.ButtonIndex == MouseButton.WheelUp) {
                    _orbitDistanceTarget = Mathf.Clamp(_orbitDistanceTarget - OrbitZoomSpeed, MinOrbitDistance, MaxOrbitDistance);
                } else if (button.ButtonIndex == MouseButton.WheelDown) {
                    _orbitDistanceTarget = Mathf.Clamp(_orbitDistanceTarget + OrbitZoomSpeed, MinOrbitDistance, MaxOrbitDistance);
                }
            }
        } else if (@event is InputEventMouseMotion motion && _orbitRotating) {
            float yawSign = InvertOrbitHorizontal ? -1f : 1f;
            float pitchSign = InvertOrbitVertical ? -1f : 1f;
            _orbitYaw += motion.Relative.X * OrbitMouseSensitivity * yawSign;
            _orbitPitch = Mathf.Clamp(
                _orbitPitch + motion.Relative.Y * OrbitMouseSensitivity * pitchSign,
                OrbitPitchMin,
                OrbitPitchMax);
        }
    }

    void HandleFollowInput(InputEvent @event) {
        if (@event is not InputEventMouseButton { Pressed: true } button) {
            return;
        }

        float delta = button.ButtonIndex switch {
            MouseButton.WheelUp => -FollowZoomSpeed,
            MouseButton.WheelDown => FollowZoomSpeed,
            _ => 0f,
        };
        if (delta == 0f) {
            return;
        }

        if (Mode == VehicleCameraMode.RearFollow) {
            _followDistanceTarget = Mathf.Clamp(_followDistanceTarget + delta, MinFollowDistance, MaxFollowDistance);
        } else {
            _siiViewBlendTarget = Mathf.Clamp(_siiViewBlendTarget + delta * 0.05f, 0f, 1f);
        }
    }

    void HandleFreeInput(InputEvent @event) {
        if (@event is InputEventMouseButton button) {
            if (button.ButtonIndex == MouseButton.Right) {
                _freeRotating = button.Pressed;
                UpdateMouseMode();
            } else if (button.ButtonIndex == MouseButton.Middle) {
                _freePanning = button.Pressed;
                UpdateMouseMode();
            } else if (button.ButtonIndex == MouseButton.Left) {
                if (button.Pressed && button.AltPressed) {
                    _freeOrbiting = true;
                    if (!_freeHasOrbitPivot) {
                        RefreshFreeOrbitPivot();
                    }
                    UpdateMouseMode();
                } else if (!button.Pressed) {
                    _freeOrbiting = false;
                    UpdateMouseMode();
                }
            } else if (button.Pressed) {
                float scrollSign = button.ButtonIndex switch {
                    MouseButton.WheelUp => 1f,
                    MouseButton.WheelDown => -1f,
                    _ => 0f,
                };
                if (scrollSign != 0f) {
                    MoveFreeAlongView(scrollSign * FreeScrollSpeed * button.Factor);
                }
            }
        } else if (@event is InputEventKey { Keycode: Key.Alt, Pressed: false } && _freeOrbiting) {
            _freeOrbiting = false;
            UpdateMouseMode();
        } else if (@event is InputEventMouseMotion motion) {
            if (_freeOrbiting && Input.IsKeyPressed(Key.Alt)) {
                ApplyFreeOrbit(motion.Relative);
            } else if (_freePanning) {
                ApplyFreePan(motion.Relative);
            } else if (_freeRotating) {
                RotateY(-motion.Relative.X * MouseSensitivity);
                RotateObjectLocal(Vector3.Right, -motion.Relative.Y * MouseSensitivity);
            }
        } else if (@event.IsActionPressed("ui_cancel")) {
            _freeRotating = false;
            _freePanning = false;
            _freeOrbiting = false;
            UpdateMouseMode();
        }
    }

    void UpdateMouseMode() {
        bool capture = Mode switch {
            VehicleCameraMode.Cockpit => true,
            VehicleCameraMode.Bumper => true,
            VehicleCameraMode.Orbit => _orbitRotating,
            VehicleCameraMode.Free => _freeRotating || _freePanning || _freeOrbiting,
            _ => false,
        };

        Input.MouseMode = capture ? Input.MouseModeEnum.Captured : Input.MouseModeEnum.Visible;
    }

    void RefreshFreeOrbitPivot() {
        _freeOrbitPivot = GlobalPosition - GlobalBasis.Z * _freeViewDistance;
        _freeHasOrbitPivot = true;
    }

    void ApplyFreeOrbit(Vector2 relative) {
        Vector3 offset = GlobalPosition - _freeOrbitPivot;
        if (offset.LengthSquared() < 0.0001f) {
            offset = -GlobalBasis.Z * _freeViewDistance;
        }

        offset = offset.Rotated(Vector3.Up, -relative.X * MouseSensitivity);
        Vector3 right = Vector3.Up.Cross(offset);
        if (right.LengthSquared() > 0.0001f) {
            right = right.Normalized();
            Vector3 pitched = offset.Rotated(right, -relative.Y * MouseSensitivity);
            Vector3 pitchedNormal = pitched.Normalized();
            if (pitchedNormal.Dot(Vector3.Up) < 0.99f && pitchedNormal.Dot(Vector3.Up) > -0.99f) {
                offset = pitched;
            }
        }

        GlobalPosition = _freeOrbitPivot + offset;
        LookAt(_freeOrbitPivot, Vector3.Up);
        _freeViewDistance = offset.Length();
    }

    void ApplyFreePan(Vector2 relative) {
        float scale = _freeViewDistance * FreePanSensitivity;
        Vector3 delta = (-GlobalBasis.X * relative.X + GlobalBasis.Y * relative.Y) * scale;
        GlobalPosition += delta;
        if (_freeHasOrbitPivot) {
            _freeOrbitPivot += delta;
        }
    }

    void MoveFreeAlongView(float distance) {
        if (Input.IsKeyPressed(Key.Shift)) {
            distance *= FreeFastMoveMultiplier;
        }

        GlobalPosition -= GlobalBasis.Z * distance;
        _freeViewDistance = Mathf.Clamp(_freeViewDistance - distance, 0.5f, 10000f);
    }
}
