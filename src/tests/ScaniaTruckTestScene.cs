using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.World;
using Godot;

namespace BusDriver;

/// <summary>
/// Dev scene that loads a Scania TDS (2012) truck straight out of the mounted game data
/// (<c>BUS_DRIVER_BASE</c> = Scania install, or <c>--path</c> next to a Scania install) and builds it
/// with <see cref="PmgMeshBuilder"/>. Proves the versioned PMD/PMG + material chain end to end, and
/// exercises the pieces a playable vehicle needs beyond the visual shell:
/// <list type="bullet">
/// <item>paint job — <c>paint_job/*.sii</c> <c>base_color</c> drives the shader's <c>use_paint</c> branch;</item>
/// <item>collision — <c>.pmc</c> box locators become one <see cref="BoxShape3D"/> per block;</item>
/// <item>animations — wiper mesh + <c>wipers.pma</c>, interior animated model + <c>wheel.pma</c>, both
/// bound through <see cref="PmaAnimationPlayer"/> onto the bone rig <see cref="PmgMeshBuilder"/> built.</item>
/// </list>
/// </summary>
public partial class ScaniaTruckTestScene : Node3D {
    const string DefaultPmd = "/vehicle/truck/scania_rcab_2009/truck.pmd";
    const string DefaultPaintJob = "/def/vehicle/truck/scania.r/paint_job/color1.sii";
    const string DefaultCollisionPmc = "/vehicle/truck/scania_rcab_2009/truck.pmc";
    const string DefaultWiperPmd = "/vehicle/truck/scania_rcab_2009/wipers.pmd";
    const string DefaultWiperPma = "/vehicle/truck/scania_rcab_2009/wipers.pma";
    const string DefaultInteriorPmd = "/vehicle/truck/scania_rcab_2009/interior/model.pmd";
    const string DefaultInteriorAnimPmd = "/vehicle/truck/scania_rcab_2009/interior/anim.pmd";
    const string DefaultInteriorAnimPma = "/vehicle/truck/scania_rcab_2009/interior/wheel.pma";

    [Export] public string PmdPath = DefaultPmd;
    [Export] public string PaintJobPath = DefaultPaintJob;
    [Export] public string CollisionPmcPath = DefaultCollisionPmc;
    [Export] public string WiperPmdPath = DefaultWiperPmd;
    [Export] public string WiperPmaPath = DefaultWiperPma;
    [Export] public string InteriorPmdPath = DefaultInteriorPmd;
    [Export] public string InteriorAnimPmdPath = DefaultInteriorAnimPmd;
    [Export] public string InteriorAnimPmaPath = DefaultInteriorAnimPma;
    [Export] public string SelftestEnvironmentVariable = "BUSDRIVER_SCANIA_SELFTEST";
    [Export] public string CaptureEnvironmentVariable = "BUSDRIVER_SCANIA_CAPTURE";
    /// <summary>Optional <c>"x,y,z"</c> debug override for the interior attachment offset.</summary>
    [Export] public string InteriorOffsetEnvironmentVariable = "BUSDRIVER_SCANIA_INTERIOR_OFFSET";

    Node3D _model;
    Node3D _interior;
    Node3D _interiorRoot;
    Vector3 _interiorOffset;
    string _interiorLocator = "";
    Camera3D _camera;
    int _frames;
    bool _finished;
    PaintJobFile? _paintJob;
    int _collisionShapes;
    PmaAnimationPlayer? _wiperAnim;
    PmaAnimationPlayer? _interiorAnim;

    public override void _Ready() {
        GD.Print($"ScaniaTruckTest: mounted base = {GamePaths.BasePath}");
        GD.Print($"ScaniaTruckTest: vfs = {GamePaths.Vfs?.GetType().Name ?? "(null)"}");

        _camera = new Camera3D { Name = "Camera", Current = true };
        AddChild(_camera);

        var light = new DirectionalLight3D {
            Name = "Sun",
            LightEnergy = 1.4f,
            RotationDegrees = new Vector3(-45f, 35f, 0f),
            ShadowEnabled = true,
        };
        AddChild(light);

        var environment = new WorldEnvironment {
            Environment = new Godot.Environment {
                BackgroundMode = Godot.Environment.BGMode.Color,
                BackgroundColor = new Color(0.45f, 0.55f, 0.68f),
                AmbientLightSource = Godot.Environment.AmbientSource.Color,
                AmbientLightColor = new Color(0.55f, 0.6f, 0.7f),
                AmbientLightEnergy = 0.8f,
                TonemapMode = Godot.Environment.ToneMapper.Aces,
            },
        };
        AddChild(environment);

        ApplyPaintJob();
        BuildModel();
        BuildCollision();
        BuildInterior();
        BuildWipers();
        FrameCamera();
    }

    public override void _ExitTree() {
        // Paint colour is process-wide state; leave it neutral for any later scene/test.
        MaterialGlobals.PaintColor = Vector3.One;
    }

    void ApplyPaintJob() {
        _paintJob = PaintJobFile.TryLoad(PaintJobPath);
        Vector3? overrideColor = ParseColorOverride(
            System.Environment.GetEnvironmentVariable("BUSDRIVER_SCANIA_PAINT"));
        if (overrideColor is { } colorOverride) {
            MaterialGlobals.PaintColor = colorOverride;
            GD.Print($"ScaniaTruckTest: paint colour override ({colorOverride.X:F3}, {colorOverride.Y:F3}, {colorOverride.Z:F3})");
            return;
        }

        if (_paintJob?.BaseColor is not { } color) {
            GD.PushWarning($"ScaniaTruckTest: no usable paint job at '{PaintJobPath}' (body stays white).");
            return;
        }

        MaterialGlobals.PaintColor = new Vector3(color.x, color.y, color.z);
        GD.Print($"ScaniaTruckTest: paint_job='{_paintJob.PaintJobPath}' base_color=({color.x:F4}, {color.y:F4}, {color.z:F4}) stock={_paintJob.Stock}");
    }

    /// <summary>Debug override: <c>BUSDRIVER_SCANIA_PAINT="0.8,0.1,0.1"</c>.</summary>
    static Vector3? ParseColorOverride(string? text) {
        if (string.IsNullOrWhiteSpace(text) || !PaintJobFile.TryParseVector(text, out Vec3 parsed)) {
            return null;
        }
        return new Vector3(parsed.x, parsed.y, parsed.z);
    }

    void BuildModel() {
        if (!GamePaths.Vfs.Exists(PmdPath)) {
            GD.PushError($"ScaniaTruckTest: model not found in mounted data: {PmdPath} (set BUS_DRIVER_BASE)");
            return;
        }

        PmgMeshBuilder.BuildReport report;
        try {
            _model = PmgMeshBuilder.BuildWithReport(PmdPath, flipZ: false, out report);
        } catch (Exception exception) {
            GD.PushError($"ScaniaTruckTest: build failed: {exception}");
            return;
        }

        AddChild(_model);
        LastReport = report;
        GD.Print($"ScaniaTruckTest: pmd={report.PmdPath} pmgMeshes={report.PmgMeshCount} groups={report.PmgGroupCount} " +
                 $"locators={report.PmgLocatorCount} instances={report.VisualMeshInstances} colliders={report.ColliderMeshes} " +
                 $"materialsApplied={report.MaterialsApplied} materialsMissing={report.MaterialsMissing} " +
                 $"materialErrors={report.MaterialErrors} meshErrors={report.MeshBuildErrors}");
    }

    /// <summary>
    /// Builds the static collision body from the model's <c>.pmc</c> box locators. PMC locators store
    /// quaternions as (w, x, y, z) — the same convention as <c>SignSpawner.ToQuaternion</c>.
    /// </summary>
    void BuildCollision() {
        if (!GamePaths.Vfs.Exists(CollisionPmcPath)) {
            GD.PushWarning($"ScaniaTruckTest: collision model not found: {CollisionPmcPath}");
            return;
        }

        try {
            var pmc = new PmcFile(CollisionPmcPath);
            var body = new StaticBody3D {
                Name = "TruckCollision",
                CollisionLayer = WorldPhysicsLayers.Terrain,
                CollisionMask = 0,
            };
            AddChild(body);

            var debugOverlay = System.Environment.GetEnvironmentVariable("BUSDRIVER_SCANIA_DEBUG_COLLISION") == "1";
            var overlayMaterial = debugOverlay
                ? new StandardMaterial3D {
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                    NoDepthTest = true,
                    AlbedoColor = new Color(1.0f, 0.16f, 0.10f, 0.18f),
                }
                : null;

            foreach (PmcFile.PmcBlock block in pmc.Collisions) {
                var transform = new Transform3D(
                    new Basis(new Quaternion(block.Rotation.y, block.Rotation.z, block.Rotation.w, block.Rotation.x)),
                    FsVec.ToGodot(block.Center));
                var shape = new CollisionShape3D {
                    Name = $"box_{_collisionShapes}",
                    Shape = new BoxShape3D { Size = FsVec.ToGodot(block.Size) },
                    Transform = transform,
                };
                body.AddChild(shape);

                if (overlayMaterial != null) {
                    AddChild(new MeshInstance3D {
                        Name = $"collision_overlay_{_collisionShapes}",
                        Mesh = new BoxMesh { Size = FsVec.ToGodot(block.Size) },
                        Transform = transform,
                        MaterialOverride = overlayMaterial,
                    });
                }

                _collisionShapes++;
            }

            GD.Print($"ScaniaTruckTest: collision pmc='{CollisionPmcPath}' version={pmc.Version} boxes={_collisionShapes} overlay={debugOverlay}");
        } catch (Exception exception) {
            GD.PushWarning($"ScaniaTruckTest: collision body failed: {exception.Message}");
        }
    }

    /// <summary>Builds the interior shell and the animated interior parts (steering wheel + dashboard).</summary>
    void BuildInterior() {
        if (!GamePaths.Vfs.Exists(InteriorPmdPath)) {
            GD.PushWarning($"ScaniaTruckTest: interior model not found: {InteriorPmdPath}");
            return;
        }

        // The interior is authored in the driver's eye space: the truck PMG carries its attachment
        // locator (`interior` = LHD, `interior1` = RHD), so build everything under that offset.
        _interiorOffset = ResolveInteriorOffset();
        _interiorRoot = new Node3D { Name = "InteriorRoot", Position = _interiorOffset };
        AddChild(_interiorRoot);
        GD.Print($"ScaniaTruckTest: interior root locator='{_interiorLocator}' offset=({_interiorOffset.X:F3}, {_interiorOffset.Y:F3}, {_interiorOffset.Z:F3})");

        try {
            _interior = PmgMeshBuilder.Build(InteriorPmdPath, 0, _interiorRoot, false, false);
            _interior.Name = "Interior";
        } catch (Exception exception) {
            GD.PushWarning($"ScaniaTruckTest: interior build failed: {exception.Message}");
        }

        if (!GamePaths.Vfs.Exists(InteriorAnimPmdPath)) {
            return;
        }

        try {
            string animPmgPath = InteriorAnimPmdPath.Replace(".pmd", ".pmg", StringComparison.OrdinalIgnoreCase);
            PmgBoneTable bones = PmgBoneTable.Load(animPmgPath);
            Node3D animated = PmgMeshBuilder.Build(InteriorAnimPmdPath, 0, _interiorRoot, false, false, bones);
            animated.Name = "InteriorAnimated";
            GD.Print($"ScaniaTruckTest: interior animated='{InteriorAnimPmdPath}' bones={bones.Count}");

            if (GamePaths.Vfs.Exists(InteriorAnimPmaPath)) {
                _interiorAnim = PmaAnimationPlayer.TryAttach(
                    animated, InteriorAnimPmaPath, loop: true,
                    logScope: "ScaniaTruckTest/interior", pmgPath: animPmgPath, autoPlay: true);
            }
        } catch (Exception exception) {
            GD.PushWarning($"ScaniaTruckTest: interior animation failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Offset of the interior model in truck space. Scania-era interiors are authored around the
    /// driver's eye point; the truck PMG names the matching attachment locators (<c>interior</c> for
    /// LHD, <c>interior1</c> for RHD), so reuse those instead of guessing a constant.
    /// </summary>
    Vector3 ResolveInteriorOffset() {
        string? overrideText = System.Environment.GetEnvironmentVariable(InteriorOffsetEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overrideText) && PaintJobFile.TryParseVector(overrideText, out Vec3 parsed)) {
            _interiorLocator = "env:" + InteriorOffsetEnvironmentVariable;
            return FsVec.ToGodot(parsed);
        }

        string pmgPath = PmdPath.Replace(".pmd", ".pmg", StringComparison.OrdinalIgnoreCase);
        if (!GamePaths.Vfs.Exists(pmgPath)) {
            return Vector3.Zero;
        }

        try {
            var pmg = new PmgFile(pmgPath);
            // The archives list `interior1` (right-hand drive) before `interior` (left-hand drive);
            // this dev scene shows the standard European LHD cab, so prefer `interior`.
            PmgFile.Locator? chosen = null;
            foreach (PmgFile.Locator locator in pmg.locators) {
                string name = locator.name.Text;
                if (name == "interior") {
                    chosen = locator;
                    break;
                }
                if (name == "interior1") {
                    chosen ??= locator;
                }
            }
            if (chosen is { } selected) {
                _interiorLocator = selected.name.Text;
                return FsVec.ToGodot(selected.position);
            }
            GD.PushWarning("ScaniaTruckTest: truck PMG has no 'interior' locator; interior stays at the model origin");
        } catch (Exception exception) {
            GD.PushWarning($"ScaniaTruckTest: interior locator lookup failed: {exception.Message}");
        }

        return Vector3.Zero;
    }

    /// <summary>Builds the wiper arm with its bone rig and plays the looping wiper clip.</summary>
    void BuildWipers() {
        if (!GamePaths.Vfs.Exists(WiperPmdPath)) {
            GD.PushWarning($"ScaniaTruckTest: wiper model not found: {WiperPmdPath}");
            return;
        }

        try {
            string wiperPmgPath = WiperPmdPath.Replace(".pmd", ".pmg", StringComparison.OrdinalIgnoreCase);
            PmgBoneTable bones = PmgBoneTable.Load(wiperPmgPath);
            Node3D wipers = PmgMeshBuilder.Build(WiperPmdPath, 0, null, false, false, bones);
            wipers.Name = "Wipers";
            AddChild(wipers);
            GD.Print($"ScaniaTruckTest: wipers='{WiperPmdPath}' bones={bones.Count}");

            if (GamePaths.Vfs.Exists(WiperPmaPath)) {
                _wiperAnim = PmaAnimationPlayer.TryAttach(
                    wipers, WiperPmaPath, loop: true,
                    logScope: "ScaniaTruckTest/wiper", pmgPath: wiperPmgPath, autoPlay: true);
            }
        } catch (Exception exception) {
            GD.PushWarning($"ScaniaTruckTest: wiper build failed: {exception.Message}");
        }
    }

    public PmgMeshBuilder.BuildReport LastReport { get; private set; }

    void FrameCamera() {
        if (_camera == null) {
            return;
        }

        Aabb bounds = new();
        bool hasBounds = false;
        if (_model != null) {
            CollectBounds(_model, ref bounds, ref hasBounds);
        }

        Vector3 center = hasBounds ? bounds.GetCenter() : Vector3.Zero;
        float radius = hasBounds ? bounds.Size.Length() * 0.5f : 3f;
        radius = Mathf.Max(radius, 0.5f);
        // Scania/SCS models face -Z in model space, so the default stands in front of the cab
        // (+X gives a 3/4 view). Override with BUSDRIVER_SCANIA_CAMERA_DIR="x,y,z" for other angles.
        Vector3 direction = new(1.5f, 0.85f, -2.6f);
        if (PaintJobFile.TryParseVector(System.Environment.GetEnvironmentVariable("BUSDRIVER_SCANIA_CAMERA_DIR"), out Vec3 parsedDirection)
            && parsedDirection.x * parsedDirection.x + parsedDirection.y * parsedDirection.y + parsedDirection.z * parsedDirection.z > 1e-6f) {
            direction = FsVec.ToGodot(parsedDirection);
        }
        _camera.GlobalPosition = center + direction.Normalized() * radius * 1.9f;
        _camera.LookAt(center, Vector3.Up);
        _camera.Far = Mathf.Max(200f, radius * 20f);
        GD.Print($"ScaniaTruckTest: bounds center={center} size={(hasBounds ? bounds.Size.ToString() : "?")} radius={radius:F2}");
    }

    static void CollectBounds(Node node, ref Aabb bounds, ref bool hasBounds) {
        if (node is VisualInstance3D visual) {
            Aabb aabb = visual.GlobalTransform * visual.GetAabb();
            bounds = hasBounds ? bounds.Merge(aabb) : aabb;
            hasBounds = true;
        }

        foreach (Node child in node.GetChildren()) {
            CollectBounds(child, ref bounds, ref hasBounds);
        }
    }

    public override void _Process(double delta) {
        _frames++;
        if (_finished) {
            return;
        }

        string capturePath = System.Environment.GetEnvironmentVariable(CaptureEnvironmentVariable);
        if (!string.IsNullOrEmpty(capturePath)) {
            int captureFrame = ParseInt(System.Environment.GetEnvironmentVariable("BUSDRIVER_SCANIA_CAPTURE_FRAMES"), 30);
            if (_frames >= captureFrame) {
                SaveCapture(capturePath);
                _finished = true;
                GetTree().Quit(0);
            }
            return;
        }

        if (System.Environment.GetEnvironmentVariable(SelftestEnvironmentVariable) == "1" && _frames >= 5) {
            _finished = true;
            RunSelftest();
            GetTree().Quit(LastSelftestFailures == 0 ? 0 : 1);
        }
    }

    int LastSelftestFailures { get; set; }

    void RunSelftest() {
        int failures = 0;
        void Check(bool condition, string message) {
            if (!condition) {
                failures++;
                GD.PrintErr($"  FAIL {message}");
            }
        }

        PmgMeshBuilder.BuildReport report = LastReport;
        Check(report != null, "model was not built");
        if (report != null) {
            Check(report.PmgMeshCount == 51, $"pmg mesh count {report.PmgMeshCount}, expected 51");
            Check(report.VisualMeshInstances > 0, "no visual mesh instances");
            Check(report.MeshBuildErrors == 0, $"{report.MeshBuildErrors} mesh build errors");
            Check(report.MaterialsApplied >= 10, $"only {report.MaterialsApplied} materials applied");
            Check(report.MaterialsMissing == 0, $"{report.MaterialsMissing} materials missing");
        }

        // Paint job: base_color reached the material globals and the paint material picked it up.
        Check(_paintJob?.BaseColor is { }, "paint job unit / base_color not resolved");
        if (_paintJob?.BaseColor is { } paint) {
            var expected = new Vector3(paint.x, paint.y, paint.z);
            Check(MaterialGlobals.PaintColor.DistanceTo(expected) < 1e-5f,
                $"paint colour {MaterialGlobals.PaintColor} did not reach MaterialGlobals (expected {expected})");
            Check(expected != Vector3.One, "paint base_color is pure white; nothing to verify");
        }

        // Collision: one box shape per .pmc collision block.
        Check(_collisionShapes > 0, "no collision shapes built from truck.pmc");

        // Interior: authored around the driver's eye point, so it must be parked on the truck PMG
        // `interior` locator instead of sitting at the model origin (which pokes out of the cab).
        Check(_interiorRoot != null, "interior root was not created");
        Check(_interiorLocator.Length > 0, "interior attachment locator was not resolved");
        Check(_interiorOffset.Length() > 0.1f, $"interior offset {_interiorOffset} points at the model origin");
        Check(_interior != null, "interior model was not built");

        // Animations: rig built, clip attached, playback advancing.
        Check(_wiperAnim != null, "wiper animation not attached");
        if (_wiperAnim != null) {
            Check(_wiperAnim.RigBoneCount > 0, $"wiper rig has {_wiperAnim.RigBoneCount} bone nodes");
            Check(_wiperAnim.HasTransformTrack, "wiper .pma has no decoded transform channels");
            Check(_wiperAnim.Player.IsPlaying(), "wiper animation not playing");
            Check(_wiperAnim.Player.CurrentAnimationPosition > 0.01,
                $"wiper animation position {_wiperAnim.Player.CurrentAnimationPosition:F3}s did not advance");
        }

        Check(_interiorAnim != null, "interior animation not attached");
        if (_interiorAnim != null) {
            Check(_interiorAnim.RigBoneCount > 0, $"interior rig has {_interiorAnim.RigBoneCount} bone nodes");
            Check(_interiorAnim.HasTransformTrack, "interior .pma has no decoded transform channels");
            Check(_interiorAnim.Player.IsPlaying(), "interior animation not playing");
        }

        LastSelftestFailures = failures;
        GD.Print(failures == 0
            ? "ScaniaTruckTest PASS"
            : $"ScaniaTruckTest FAIL ({failures} failed)");
    }

    void SaveCapture(string path) {
        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(path);
        if (error != Error.Ok) {
            GD.PushError($"ScaniaTruckTest: capture failed ({error}): {path}");
            return;
        }
        GD.Print($"ScaniaTruckTest: capture saved to {path}");
    }

    static int ParseInt(string? text, int fallback) =>
        int.TryParse(text, out int value) && value > 0 ? value : fallback;
}
