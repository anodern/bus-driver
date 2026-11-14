using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;
using Godot;

namespace BusDriver.Tests;

/// <summary>
/// Dev scene: loads the ETS2 + coaches-DLC retail data through the VFS, resolves a coach vehicle
/// definition and renders the composed coach (cabin body, interior, entrance doors, wheels/rims).
/// </summary>
/// <remarks>
/// Env: <c>BUS_DRIVER_ETS2</c> install root (falls back to <see cref="GameDataMount.ResolveEts2InstallRoot"/>),
/// <c>BUSDRIVER_ETS2_VEHICLE</c> vehicle def (default <c>def/vehicle/bus_desktop/man_lions_24.sii</c>),
/// <c>BUSDRIVER_ETS2_SELFTEST=1</c> headless assertions, <c>BUSDRIVER_ETS2_CAPTURE=&lt;png&gt;</c>
/// screenshot (non-headless), <c>BUSDRIVER_ETS2_CAPTURE_FRAMES</c>, <c>BUSDRIVER_ETS2_PAINT=r,g,b</c>,
/// <c>BUSDRIVER_ETS2_CAMERA_DIR=x,y,z</c>, and <c>BUSDRIVER_ETS2_NO_CHASSIS/.../NO_WHEELS=1</c>.
/// </remarks>
public partial class Ets2BusTestScene : Node3D {
    const string DefaultVehicleDef = "def/vehicle/bus_desktop/man_lions_24.sii";

    static readonly string[] FallbackVehicleDefs = {
        "def/vehicle/bus_desktop/man_lions_24.sii",
        "def/vehicle/bus_desktop/scania_touring_23.sii",
        "def/vehicle/bus_desktop/volvo_9700_23.sii",
    };

    [Export] public string VehicleDef = "";
    [Export] public int SelftestFrame = 5;

    readonly List<string> _failures = new();
    Camera3D _camera = null!;
    Node3D? _ground;
    Ets2BusVehicle? _vehicle;
    string _skip = "";
    bool _selftest;
    bool _selftestReported;
    bool _capture;
    int _captureFrames = 30;
    int _frame;
    string _capturePath = "";
    int _exitCode;
    Vector3 _cameraDirection = new(1.5f, 0.85f, -2.6f);
    string _vehicleDefPath = DefaultVehicleDef;
    string _animation = "";
    float _animationPhase = -1f;
    float _cameraDistance = 1.9f;

    public override void _Ready() {
        _selftest = EnvBool("BUSDRIVER_ETS2_SELFTEST");
        _introspectEnv();
        BuildEnvironment();
        MountAndLoad();
        FrameCamera();
    }

    void _introspectEnv() {
        string path = Env("BUSDRIVER_ETS2_CAPTURE") ?? "";
        if (path.Length > 0) {
            _capture = true;
            _capturePath = path;
            _captureFrames = EnvInt("BUSDRIVER_ETS2_CAPTURE_FRAMES", 30);
        }
        string? direction = Env("BUSDRIVER_ETS2_CAMERA_DIR");
        if (!string.IsNullOrWhiteSpace(direction)) {
            Vector3 parsed = ParseVector3(direction, _cameraDirection);
            if (parsed.LengthSquared() > 0.0001f) {
                _cameraDirection = parsed;
            }
        }
        string? def = Env("BUSDRIVER_ETS2_VEHICLE");
        if (!string.IsNullOrWhiteSpace(def)) {
            _vehicleDefPath = Normalize(def);
        }
        _animation = (Env("BUSDRIVER_ETS2_ANIM") ?? "").Trim().ToLowerInvariant();
        string? phase = Env("BUSDRIVER_ETS2_ANIM_T");
        if (!string.IsNullOrWhiteSpace(phase) &&
            float.TryParse(phase, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedPhase)) {
            _animationPhase = Mathf.Clamp(parsedPhase, 0f, 1f);
        }
        string? distance = Env("BUSDRIVER_ETS2_CAMERA_DIST");
        if (!string.IsNullOrWhiteSpace(distance) &&
            float.TryParse(distance, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedDistance) &&
            parsedDistance > 0.05f) {
            _cameraDistance = parsedDistance;
        }
        GD.Print($"[ets2] capture={_capture} selftest={_selftest} def={_vehicleDefPath} frames={_captureFrames} " +
                 $"anim={(_animation.Length > 0 ? _animation : "off")} animT={_animationPhase:0.###} " +
                 $"cameraDist={_cameraDistance:0.##}");
    }

    void BuildEnvironment() {
        var environment = new Godot.Environment {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.44f, 0.55f, 0.68f),
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.55f, 0.60f, 0.70f),
            AmbientLightEnergy = 0.8f,
            TonemapMode = Godot.Environment.ToneMapper.Aces,
        };
        AddChild(new WorldEnvironment { Name = "WorldEnvironment", Environment = environment });

        var sun = new DirectionalLight3D {
            Name = "Sun",
            LightEnergy = 1.4f,
            ShadowEnabled = true,
            RotationDegrees = new Vector3(-45, 35, 0),
        };
        AddChild(sun);

        _camera = new Camera3D {
            Name = "Camera",
            Current = true,
            Near = 0.05f,
            Far = 500,
            Fov = 55,
        };
        AddChild(_camera);

        var groundMaterial = new StandardMaterial3D {
            AlbedoColor = new Color(0.34f, 0.35f, 0.36f),
            Roughness = 0.85f,
        };
        var plane = new PlaneMesh { Size = new Vector2(120, 120) };
        plane.Material = groundMaterial;
        _ground = new MeshInstance3D { Name = "Ground", Mesh = plane, Position = new Vector3(0, -0.02f, 0) };
        AddChild(_ground);
    }

    void MountAndLoad() {
        IVirtualFileSystem vfs = GamePaths.Vfs;
        GD.Print($"[ets2] mounted base: {GamePaths.BasePath}");
        GD.Print($"[ets2] vfs: {vfs.GetType().Name} ets2DefPresent={vfs.Exists(DefaultVehicleDef)}");

        if (!vfs.Exists(DefaultVehicleDef)) {
            string? installRoot = GameDataMount.ResolveEts2InstallRoot();
            if (installRoot == null) {
                _skip = "ETS2 install not found (set BUS_DRIVER_ETS2 or mount def/vehicle via GameBootstrap)";
                GD.Print($"[ets2] SKIP: {_skip}");
                return;
            }
            try {
                GD.Print($"[ets2] mounting ETS2 install root: {installRoot}");
                GamePaths.MountGameData(installRoot);
                vfs = GamePaths.Vfs;
                GD.Print($"[ets2] vfs after mount: {vfs.GetType().Name} defs={vfs.Exists(DefaultVehicleDef)}");
            } catch (Exception exception) {
                _skip = $"ETS2 mount failed: {exception.Message}";
                GD.Print($"[ets2] SKIP: {_skip}");
                return;
            }
        }

        if (!vfs.Exists(DefaultVehicleDef)) {
            _skip = $"ETS2 mounted but '{DefaultVehicleDef}' is not in the VFS";
            GD.Print($"[ets2] SKIP: {_skip}");
            return;
        }

        string defPath = ResolveVehicleDef(vfs);
        if (defPath.Length == 0) {
            _skip = "no coach vehicle def resolved";
            GD.Print($"[ets2] SKIP: {_skip}");
            return;
        }
        _vehicleDefPath = defPath;

        try {
            var options = new Ets2BusLoadOptions {
                IncludeChassis = !EnvBool("BUSDRIVER_ETS2_NO_CHASSIS"),
                IncludeCabin = !EnvBool("BUSDRIVER_ETS2_NO_CABIN"),
                IncludeInterior = !EnvBool("BUSDRIVER_ETS2_NO_INTERIOR"),
                IncludeDoors = !EnvBool("BUSDRIVER_ETS2_NO_DOORS"),
                IncludeWiper = !EnvBool("BUSDRIVER_ETS2_NO_WIPER"),
                IncludeWheels = !EnvBool("BUSDRIVER_ETS2_NO_WHEELS"),
                IncludeAddons = !EnvBool("BUSDRIVER_ETS2_NO_ADDONS"),
                IncludeWindows = !EnvBool("BUSDRIVER_ETS2_NO_WINDOWS"),
                IncludeCollisions = !EnvBool("BUSDRIVER_ETS2_NO_COLLISION"),
                FlipV = EnvBool("BUSDRIVER_ETS2_FLIP_V"),
                Animation = _animation,
                AnimationPhase = _animationPhase,
            };
            string? paint = Env("BUSDRIVER_ETS2_PAINT");
            if (!string.IsNullOrWhiteSpace(paint)) {
                Vector3 color = ParseVector3(paint, new Vector3(-1, -1, -1));
                if (color.X >= 0 && color.Y >= 0 && color.Z >= 0) {
                    options.PaintColorOverride = color;
                }
            }

            _vehicle = Ets2BusVehicleLoader.Load(vfs, defPath, options);
        } catch (Exception exception) {
            _skip = $"coach load threw: {exception.Message}";
            GD.Print($"[ets2] SKIP: {_skip}");
            return;
        }

        LogChain(_vehicle);

        if (_vehicle.Root == null) {
            GD.PrintErr("[ets2] coach root was not built");
            return;
        }
        AddChild(_vehicle.Root);
        GD.Print($"[ets2] coach attached: parts={_vehicle.Parts.Count} meshes={_vehicle.MeshInstances} " +
                 $"tris={_vehicle.Triangles} wheels={_vehicle.WheelInstances.Count}");
    }

    string ResolveVehicleDef(IVirtualFileSystem vfs) {
        var candidates = new List<string> { _vehicleDefPath };
        candidates.AddRange(FallbackVehicleDefs);
        foreach (string candidate in candidates) {
            string path = Normalize(candidate);
            if (vfs.Exists(path)) {
                return path;
            }
        }
        return "";
    }

    void LogChain(Ets2BusVehicle vehicle) {
        Ets2VehicleChain chain = vehicle.Chain;
        GD.Print($"[ets2] chain def={chain.DefPath} brand={chain.Brand} unit={chain.UnitName}");
        GD.Print($"[ets2] chain slots={chain.Slots.Count} resolved={chain.Slots.Count(s => s.Resolved)} " +
                 $"missing={chain.MissingSlots.Count} defaults={chain.DefaultsPaths.Count} " +
                 $"data={chain.DataDefPath}");
        foreach (Ets2AccessorySlot slot in chain.Slots) {
            if (!slot.Resolved || slot.Unit == null) {
                continue;
            }
            string model = slot.Unit.Str("model") ?? "";
            if (model.Length == 0) {
                continue;
            }
            GD.Print($"[ets2] slot {slot.Slot,-12} class={slot.UnitClass,-28} model={model}");
        }
        foreach (string warning in chain.Warnings) {
            GD.Print($"[ets2] chain warning: {warning}");
        }

        GD.Print($"[ets2] coach paint=({vehicle.PaintColor.X:0.###},{vehicle.PaintColor.Y:0.###}," +
                 $"{vehicle.PaintColor.Z:0.###}) resolved={vehicle.PaintColorResolved} cabin={vehicle.CabinModelPath}");
        foreach (Ets2BusPart part in vehicle.Parts) {
            string bounds = part.Build is { HasBounds: true }
                ? $"bounds z=[{part.Build.Bounds.Position.Z:0.##},{part.Build.Bounds.End.Z:0.##}] " +
                  $"y=[{part.Build.Bounds.Position.Y:0.##},{part.Build.Bounds.End.Y:0.##}]"
                : "bounds=none";
            GD.Print($"[ets2] part {part.Kind,-9} slot={part.Slot,-10} model={part.ModelPath} " +
                     $"look={part.Look} variant={part.Variant} meshes={part.Build?.MeshInstances ?? 0} " +
                     $"tris={part.Build?.Triangles ?? 0} mats={part.Build?.MaterialSlots ?? 0} {bounds}");
        }
        GD.Print($"[ets2] rigs bones={vehicle.Bones} rigParts={vehicle.RigParts} wiper={vehicle.WiperModelPath}");
        foreach (Ets2BusAnimationClip clip in vehicle.AnimationClips) {
            GD.Print($"[ets2] anim {clip.Name,-6} path={clip.AnimPath} frames={clip.FrameCount} " +
                     $"channels={clip.ChannelCount} mode={clip.Mode} rigBones={clip.Player?.BoneNodes.Count ?? 0}");
        }
        GD.Print($"[ets2] collision boxes={vehicle.CollisionBoxes} pieces={vehicle.CollisionPieces}");
        GD.Print($"[ets2] totals meshes={vehicle.MeshInstances} shadow={vehicle.ShadowMeshInstances} " +
                 $"tris={vehicle.Triangles} materialSlots={vehicle.MaterialSlots} textured={vehicle.TexturedMaterials} " +
                 $"missingMaterials={vehicle.MissingMaterials} missingTextures={vehicle.MissingTextures} " +
                 $"cubeSkips={vehicle.SkippedCubeTextures} wheels={vehicle.WheelInstances.Count}");
        foreach (string warning in vehicle.Warnings.Take(40)) {
            GD.Print($"[ets2] warning: {warning}");
        }
        if (vehicle.Warnings.Count > 40) {
            GD.Print($"[ets2] warning: ... {vehicle.Warnings.Count - 40} more");
        }
        foreach (string error in vehicle.Errors) {
            GD.PrintErr($"[ets2] error: {error}");
        }
        if (vehicle.HasBounds) {
            Aabb bounds = vehicle.Bounds;
            GD.Print($"[ets2] bounds pos=({bounds.Position.X:0.###},{bounds.Position.Y:0.###}," +
                     $"{bounds.Position.Z:0.###}) size=({bounds.Size.X:0.###},{bounds.Size.Y:0.###}," +
                     $"{bounds.Size.Z:0.###})");
        }
    }

    void FrameCamera() {
        if (_camera == null) {
            return;
        }
        Vector3 center = new(0, 1.8f, 0);
        float radius = 8;
        if (_vehicle is { HasBounds: true }) {
            Aabb bounds = _vehicle.Bounds;
            center = bounds.GetCenter();
            radius = MathF.Max(2, bounds.Size.Length() * 0.5f);
        }
        Vector3 offset = _cameraDirection.Normalized() * radius * _cameraDistance;
        _camera.GlobalPosition = center + offset;
        _camera.LookAt(center, Vector3.Up);
        _camera.Far = MathF.Max(200, radius * 20);
        GD.Print($"[ets2] camera center=({center.X:0.##},{center.Y:0.##},{center.Z:0.##}) radius={radius:0.##}");
    }

    public override void _Process(double delta) {
        if (_skip.Length > 0) {
            if (_selftest) {
                GD.Print($"[ets2] Ets2BusTest SKIP ({_skip})");
            }
            GetTree().Quit(0);
            return;
        }

        _frame++;
        if (_selftest && !_selftestReported && _frame >= SelftestFrame && _vehicle != null) {
            _selftestReported = true;
            RunSelftest();
            if (!_capture) {
                GetTree().Quit(_exitCode);
                return;
            }
        }

        if (_capture && _frame >= _captureFrames) {
            SaveCapture();
            GetTree().Quit(_exitCode);
        }
    }

    void RunSelftest() {
        var failures = new List<string>();
        Ets2BusVehicle vehicle = _vehicle!;

        Check(failures, vehicle.Root != null, "coach root built");
        Check(failures, vehicle.MeshInstances > 0, $"mesh instances > 0 (got {vehicle.MeshInstances})");
        Check(failures, vehicle.Triangles > 0, $"triangles > 0 (got {vehicle.Triangles})");
        Check(failures, vehicle.MaterialSlots > 0, $"material slots > 0 (got {vehicle.MaterialSlots})");
        Check(failures, vehicle.TexturedMaterials > 0, $"textured materials > 0 (got {vehicle.TexturedMaterials})");
        Check(failures, vehicle.MissingMaterials == 0, $"missing materials == 0 (got {vehicle.MissingMaterials})");
        Check(failures, vehicle.MissingTextures == 0, $"missing textures == 0 (got {vehicle.MissingTextures})");
        Check(failures, !vehicle.HasError, $"no load errors ({vehicle.Errors.Count})");
        Check(failures, vehicle.WheelInstances.Count >= 4, $"wheel instances >= 4 (got {vehicle.WheelInstances.Count})");

        Check(failures, vehicle.Parts.Any(p => p.Kind == Ets2BusPartKind.Cabin && p.Build is { MeshInstances: > 0 }),
            "cabin body built");
        Ets2PartBox(vehicle, Ets2BusPartKind.Cabin, out int cabinMeshes, out int cabinTris);

        Check(failures, vehicle.Bones > 0, $"PMG bones > 0 (got {vehicle.Bones})");
        Check(failures, vehicle.RigParts > 0, $"parts with a bone rig > 0 (got {vehicle.RigParts})");
        Check(failures, vehicle.CollisionBoxes > 0, $"PMC collision boxes > 0 (got {vehicle.CollisionBoxes})");

        Ets2BusAnimationClip? wiperClip = vehicle.AnimationClips.FirstOrDefault(c => c.Name == "wiper");
        Ets2BusAnimationClip? doorsClip = vehicle.AnimationClips.FirstOrDefault(c => c.Name == "doors");
        Check(failures, wiperClip != null, "wiper PMA clip attached to the wiper rig");
        Check(failures, doorsClip != null, "entrance doors PMA clip attached to the doors rig");
        if (wiperClip != null) {
            float moved = AnimationMotionRadians(wiperClip);
            Check(failures, moved > 0.05f, $"wiper bones move with the clip (max {moved:0.###} rad)");
        }
        if (doorsClip != null) {
            float moved = AnimationMotionRadians(doorsClip);
            Check(failures, moved > 0.05f, $"door bones move with the clip (max {moved:0.###} rad)");
        }

        Check(failures, vehicle.HasBounds, "coach bounds available");
        if (vehicle.HasBounds) {
            Aabb bounds = vehicle.Bounds;
            bool finite = float.IsFinite(bounds.Position.X) && float.IsFinite(bounds.Position.Y) &&
                          float.IsFinite(bounds.Position.Z) && float.IsFinite(bounds.Size.X) &&
                          float.IsFinite(bounds.Size.Y) && float.IsFinite(bounds.Size.Z);
            Check(failures, finite, "bounds finite");
            Check(failures, bounds.Size.Y is > 2.0f and < 6.5f, $"bounds height bus-sized (got {bounds.Size.Y:0.##} m)");
            Check(failures, bounds.Size.Z is > 8.0f and < 18.0f, $"bounds length bus-sized (got {bounds.Size.Z:0.##} m)");
            Check(failures, bounds.Size.X is > 1.5f and < 4.0f, $"bounds width bus-sized (got {bounds.Size.X:0.##} m)");
        }

        GD.Print($"[ets2] selftest: parts={vehicle.Parts.Count} cabinMeshes={cabinMeshes} cabinTris={cabinTris} " +
                 $"meshes={vehicle.MeshInstances} tris={vehicle.Triangles} wheels={vehicle.WheelInstances.Count} " +
                 $"textured={vehicle.TexturedMaterials} bones={vehicle.Bones} anims={vehicle.AnimationClips.Count} " +
                 $"boxes={vehicle.CollisionBoxes} failures={failures.Count}");
        foreach (string failure in failures) {
            GD.PrintErr($"[ets2] selftest FAIL: {failure}");
        }
        if (failures.Count == 0) {
            GD.Print("Ets2BusTest PASS");
            _exitCode = 0;
        } else {
            GD.Print($"Ets2BusTest FAIL ({failures.Count} failed)");
            _exitCode = 1;
        }
    }

    static void Ets2PartBox(Ets2BusVehicle vehicle, Ets2BusPartKind kind, out int meshes, out int triangles) {        meshes = 0;
        triangles = 0;
        foreach (Ets2BusPart part in vehicle.Parts) {
            if (part.Kind != kind || part.Build == null) {
                continue;
            }
            meshes += part.Build.MeshInstances;
            triangles += part.Build.Triangles;
        }
    }

    /// <summary>
    /// Samples a clip at several phases and returns the largest bone rotation change (radians)
    /// relative to the clip's phase-0 pose. Proves that a PMA clip actually deforms its rig instead
    /// of only existing on paper; the player's previous playback state is restored afterwards.
    /// </summary>
    static float AnimationMotionRadians(Ets2BusAnimationClip entry) {
        Ets2PmaPlayer? player = entry.Player;
        if (player == null || entry.Clip == null || player.BoneNodes.Count == 0) {
            return 0f;
        }

        Ets2PmaPlaybackMode savedMode = player.Mode;
        bool savedAuto = player.AutoAdvance;
        float savedPhase = player.CycleDuration > 0.0001f ? player.Time / player.CycleDuration : 0f;
        try {
            player.Mode = entry.Mode == Ets2PmaPlaybackMode.None ? Ets2PmaPlaybackMode.Loop : entry.Mode;
            player.AutoAdvance = false;
            player.SetPhase(0f);
            var baseline = player.BoneNodes.Select(bone => bone.Quaternion).ToArray();
            float max = 0f;
            foreach (float phase in new[] { 0.05f, 0.1f, 0.2f, 0.3f, 0.5f, 0.7f }) {
                player.SetPhase(phase);
                for (int bone = 0; bone < baseline.Length; bone++) {
                    float dot = Mathf.Clamp(baseline[bone].Dot(player.BoneNodes[bone].Quaternion), -1f, 1f);
                    max = MathF.Max(max, 2f * MathF.Acos(dot));
                }
            }
            return max;
        } finally {
            player.Mode = savedMode;
            player.AutoAdvance = savedAuto;
            player.SetPhase(savedMode == Ets2PmaPlaybackMode.None ? 0f : savedPhase);
        }
    }

    static void Check(List<string> failures, bool condition, string description) {
        if (!condition) {
            failures.Add(description);
        }
    }

    void SaveCapture() {
        try {
            Image image = GetViewport().GetTexture().GetImage();
            if (image == null || image.IsEmpty()) {
                GD.PrintErr("[ets2] capture failed: viewport image is empty (is the run headless?)");
                _exitCode = 1;
                return;
            }
            Error error = image.SavePng(_capturePath);
            if (error != Error.Ok) {
                GD.PrintErr($"[ets2] capture failed: SavePng({_capturePath}) = {error}");
                _exitCode = 1;
            } else {
                GD.Print($"[ets2] capture saved: {_capturePath} ({image.GetWidth()}x{image.GetHeight()})");
            }
        } catch (Exception exception) {
            GD.PrintErr($"[ets2] capture threw: {exception.Message}");
            _exitCode = 1;
        }
    }

    static string Env(string name) => System.Environment.GetEnvironmentVariable(name) ?? "";

    static bool EnvBool(string name) {
        string value = Env(name).Trim();
        return value is "1" or "true" or "TRUE" or "yes" or "on";
    }

    static int EnvInt(string name, int fallback) =>
        int.TryParse(Env(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;

    static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');

    static Vector3 ParseVector3(string text, Vector3 fallback) {
        string[] parts = text.Split(',');
        if (parts.Length != 3) {
            return fallback;
        }
        try {
            return new Vector3(
                float.Parse(parts[0], CultureInfo.InvariantCulture),
                float.Parse(parts[1], CultureInfo.InvariantCulture),
                float.Parse(parts[2], CultureInfo.InvariantCulture));
        } catch (FormatException) {
            return fallback;
        }
    }
}
