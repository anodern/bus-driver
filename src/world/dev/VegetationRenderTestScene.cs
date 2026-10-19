using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Dev harness for <see cref="VegetationRenderer"/>: proves that the billboard MultiMesh path renders
/// correctly (upright, camera-facing, alpha-cut, textured, per-instance tinted) without depending on the
/// core vegetation planner / def loader — the six shipped models are hardcoded here.
///
/// <para>Scene layout: a grey ground plane, sun/sky from <see cref="OutdoorSceneLighting"/>, a camera and
/// <see cref="InstanceCount"/> synthetic instances scattered in an <see cref="AreaSize"/>² jittered grid
/// whose model index cycles diagonally (so every row, including the nearest one, shows all six models).
/// A subset also gets fake-shadow band quads (<see cref="VegetationRenderer.AttachShadowQuads"/>), plus
/// four isolated quads on open ground for an unambiguous "darker than the ground" pixel check.</para>
///
/// <para>Run (windowed, renders): set <c>BUSDRIVER_VEG_CAPTURE=&lt;png&gt;</c>; after ~30 frames the viewport
/// is saved and the process quits 0. <c>BUSDRIVER_VEG_QUIT=1</c> quits without a screenshot (headless run).</para>
/// </summary>
public partial class VegetationRenderTestScene : Node3D {
    /// <summary>Original <c>vegetation.def</c> model index + path (six real models, one per visual class).</summary>
    static readonly (int DefIndex, string PmdPath)[] TestModels = [
        (0, "/model/vegetation/trees_green/oak1.pmd"),
        (2, "/model/vegetation/trees_green/bush1.pmd"),
        (5, "/model/vegetation/trees_green/spruce1.pmd"),
        (9, "/model/vegetation/trees_leaf/bush1.pmd"),
        (26, "/model/vegetation/trees_desert/bush1.pmd"),
        (39, "/model/vegetation/trees_green/spruce1_s.pmd"),
    ];

    const int CaptureWarmupFrames = 30;
    const int QuitWarmupFrames = 5;

    [Export] public Vector3 CameraPosition = new(0f, 14f, 40f);
    [Export] public Vector3 CameraTarget = new(0f, 8f, 0f);
    [Export] public float AreaSize = 30f;
    [Export] public int InstanceCount = 80;
    [Export] public int ShadowQuadStride = 7;
    [Export] public ulong RandomSeed = 20261019UL;

    readonly List<VegetationInstance> _instances = [];
    Node3D? _vegetation;
    string _capturePath = "";
    int _captureFrame = CaptureWarmupFrames;
    bool _quitWithoutCapture;
    int _frames;

    public override void _Ready() {
        _capturePath = OS.GetEnvironment("BUSDRIVER_VEG_CAPTURE").Trim();
        _quitWithoutCapture = OS.GetEnvironment("BUSDRIVER_VEG_QUIT") == "1";
        _captureFrame = ParseEnvInt("BUSDRIVER_VEG_CAPTURE_FRAMES", CaptureWarmupFrames);

        try {
            if (GamePaths.ValidateBase(out string message)) {
                GD.Print($"VegetationRenderTest: {message}");
            } else {
                GD.PushError($"VegetationRenderTest: game data unavailable - {message}");
            }
        } catch (Exception e) {
            GD.PushError($"VegetationRenderTest: game data check failed - {e.Message}");
        }

        AddChild(OutdoorSceneLighting.CreateSun());
        AddChild(OutdoorSceneLighting.CreateWorldEnvironment());
        BuildGround();
        BuildCamera();

        VegetationDef def = BuildSyntheticDef();
        BuildInstances(def);

        Transform3D parentWorld = GlobalTransform;
        VegetationRenderer.VerboseLogging = true;
        _vegetation = VegetationRenderer.Attach(this, parentWorld, _instances, def, "vegetation");
        List<VegetationShadowQuad> shadowQuads = BuildShadowQuads(_instances);
        Node3D? shadowNodes = VegetationRenderer.AttachShadowQuads(this, parentWorld, shadowQuads, "vegetation_shadows");

        LogSyntheticDef(def);
        LogAndCheckRender();
        GD.Print($"VEGETATION_SHADOWS quads={shadowQuads.Count} node={(shadowNodes != null)}");
        BuildHud(def);

        if (!string.IsNullOrEmpty(_capturePath)) {
            GD.Print($"VegetationRenderTest: capture scheduled at frame {_captureFrame} -> '{_capturePath}'");
        } else if (_quitWithoutCapture) {
            GD.Print("VegetationRenderTest: quit-without-capture run");
        } else {
            GD.Print("VegetationRenderTest: interactive run (set BUSDRIVER_VEG_CAPTURE=<png> or BUSDRIVER_VEG_QUIT=1)");
        }
    }

    public override void _Process(double delta) {
        if (!string.IsNullOrEmpty(_capturePath)) {
            _frames++;
            if (_frames >= _captureFrame) {
                CaptureAndQuit();
            }

            return;
        }

        if (_quitWithoutCapture) {
            _frames++;
            if (_frames >= QuitWarmupFrames) {
                GD.Print("VEGETATION_RENDER_EXIT quit-without-capture");
                GetTree().Quit(0);
            }
        }
    }

    // ------------------------------------------------------------------------------------------
    // Synthetic inputs (no dependency on VegetationDefLoader / VegetationPlanner).
    // ------------------------------------------------------------------------------------------

    static VegetationDef BuildSyntheticDef() {
        var models = new VegetationModelDef[TestModels.Length];
        for (int i = 0; i < TestModels.Length; i++) {
            models[i] = new VegetationModelDef { Path = TestModels[i].PmdPath };
        }

        return new VegetationDef {
            Models = models,
            Schemes = [
                new VegetationScheme {
                    Name = "render-test",
                    ModelIndices = [0, 1, 2, 3, 4, 5],
                    RoadOffMin = 10f,
                    RoadOffMax = 100f,
                    WrapSize = 450f,
                    Variation = true,
                    Shadows = true,
                },
            ],
        };
    }

    /// <summary>
    /// ~80 instances in an <see cref="AreaSize"/>² patch. A jittered 10x8 grid; the model index cycles
    /// diagonally so every row — in particular the row nearest the camera — shows all six models, which
    /// makes the capture evidence for "all texture families + tints render" direct. Tints follow the real
    /// 128..245 brightness range; y = 0 (flat test ground).
    /// </summary>
    void BuildInstances(VegetationDef def) {
        var rng = new Random((int)RandomSeed);
        int modelCount = def.Models.Length;
        int columns = 10;
        int rows = Math.Max(1, (int)MathF.Ceiling(InstanceCount / (float)columns));
        float cellX = AreaSize / columns;
        float cellZ = AreaSize / rows;

        _instances.Clear();
        for (int row = 0; row < rows; row++) {
            float z = -AreaSize * 0.5f + (row + 0.5f) * cellZ + Jitter(rng, cellZ * 0.28f);
            for (int column = 0; column < columns && _instances.Count < InstanceCount; column++) {
                float x = -AreaSize * 0.5f + (column + 0.5f) * cellX + Jitter(rng, cellX * 0.28f);
                // Diagonal model cycling: the nearest row alone shows every model at least once.
                int model = (row + column) % modelCount;
                _instances.Add(new VegetationInstance {
                    Position = new Vec3(x, 0f, z),
                    Normal = new Vec3(0f, 1f, 0f),
                    ModelIndex = model,
                    Tint = (byte)rng.Next(128, 246),
                });
            }
        }

        GD.Print($"VegetationRenderTest: {_instances.Count} synthetic instances in " +
                 $"{AreaSize:F0}x{AreaSize:F0} m ({columns}x{rows} jittered grid, model index cycles " +
                 $"diagonally), tints 128..245, {modelCount} models");
    }

    static float Jitter(Random rng, float amplitude) => ((float)rng.NextDouble() * 2f - 1f) * amplitude;

    /// <summary>
    /// Fake-shadow band quads: one 5x5 m quad under every <see cref="ShadowQuadStride"/>-th instance
    /// (renderer integration test), plus four isolated 4x4 m "demo" quads on open ground in front of the
    /// patch, where the darkening can be compared against unobstructed, evenly lit terrain by eye/pixel.
    /// Corner order is the same P0/P1/P2/P3 "Z" order <see cref="BusDriver.Core.world.VegetationPlanner"/>
    /// uses.
    /// </summary>
    List<VegetationShadowQuad> BuildShadowQuads(List<VegetationInstance> instances) {
        var quads = new List<VegetationShadowQuad>();
        int stride = Math.Max(1, ShadowQuadStride);
        const float half = 2.5f;
        for (int i = 0; i < instances.Count; i += stride) {
            VegetationInstance instance = instances[i];
            quads.Add(MakeQuad(instance.Position.x, instance.Position.z, instance.Position.y, half));
        }

        // Isolated verification quads on clean ground between the camera and the vegetation patch.
        const float demoHalf = 2f;
        float demoZ = AreaSize * 0.5f + 6f;
        foreach (float demoX in new[] { -9f, -3f, 3f, 9f }) {
            quads.Add(MakeQuad(demoX, demoZ, 0f, demoHalf));
        }

        return quads;
    }

    static VegetationShadowQuad MakeQuad(float x, float z, float y, float half) => new() {
        P0 = new Vec3(x - half, y, z - half),
        P1 = new Vec3(x + half, y, z - half),
        P2 = new Vec3(x - half, y, z + half),
        P3 = new Vec3(x + half, y, z + half),
    };

    // ------------------------------------------------------------------------------------------
    // Scene building.
    // ------------------------------------------------------------------------------------------

    void BuildGround() {
        AddChild(new MeshInstance3D {
            Name = "Ground",
            Mesh = new PlaneMesh { Size = new Vector2(160f, 160f) },
            MaterialOverride = new StandardMaterial3D {
                AlbedoColor = new Color(0.35f, 0.37f, 0.35f),
                Roughness = 1f,
            },
        });
    }

    void BuildCamera() {
        var camera = new Camera3D {
            Name = "Camera3D",
            Position = CameraPosition,
            Current = true,
            Fov = 60f,
            Near = 0.1f,
            Far = 1200f,
        };
        AddChild(camera);
        camera.LookAt(CameraTarget, Vector3.Up);

        // Rotation-vs-translation check for the billboard rule: rotate the camera in place around
        // its own Y axis without moving it. Tree billboards face the camera POSITION, so they must
        // keep their orientation while only the projection changes.
        int yawDegrees = ParseEnvInt("BUSDRIVER_VEG_CAMERA_YAW", 0);
        if (yawDegrees != 0) {
            camera.RotateObjectLocal(Vector3.Up, Mathf.DegToRad(yawDegrees));
            GD.Print($"VegetationRenderTest: camera in-place yaw={yawDegrees} deg (position unchanged)");
        }
    }

    void BuildHud(VegetationDef def) {
        var layer = new CanvasLayer { Name = "Hud" };
        AddChild(layer);

        var lines = new List<string> {
            "VegetationRenderTest — billboard MultiMesh renderer",
            $"instances={_instances.Count}  models={def.Models.Length}  tint=128..245  area={AreaSize:F0}x{AreaSize:F0} m",
            "models (def index -> pmd):",
        };
        for (int i = 0; i < TestModels.Length; i++) {
            int count = 0;
            foreach (VegetationInstance instance in _instances) {
                if (instance.ModelIndex == i) {
                    count++;
                }
            }

            lines.Add($"  {i}: def{TestModels[i].DefIndex} n={count}  {TestModels[i].PmdPath}");
        }

        lines.Add(_vegetation != null
            ? "VEGETATION_RENDER_OK"
            : "VEGETATION_RENDER_FAIL (see console)");
        lines.Add("4 isolated dark squares in front = fake-shadow quads (alpha 0.14 = original 0.86 darkening)");
        if (!string.IsNullOrEmpty(_capturePath)) {
            lines.Add($"capture -> {_capturePath}");
        }

        var hud = new Label {
            Name = "Status",
            Position = new Vector2(12f, 10f),
            Text = string.Join('\n', lines),
        };
        hud.AddThemeColorOverride("font_color", Colors.White);
        hud.AddThemeColorOverride("font_outline_color", Colors.Black);
        hud.AddThemeConstantOverride("outline_size", 4);
        hud.AddThemeFontSizeOverride("font_size", 14);
        layer.AddChild(hud);
    }

    // ------------------------------------------------------------------------------------------
    // Console diagnostics: this is what CI / a headless run checks besides the screenshot.
    // ------------------------------------------------------------------------------------------

    void LogSyntheticDef(VegetationDef def) {
        GD.Print($"VEGETATION_DEF models={def.Models.Length} schemes={def.Schemes.Length} (synthetic, " +
                 "real model paths; no core loader dependency)");
        for (int i = 0; i < def.Models.Length; i++) {
            GD.Print($"VEGETATION_MODEL_DEF index={i} def={TestModels[i].DefIndex} path={def.Models[i].Path}");
        }
    }

    void LogAndCheckRender() {
        if (_vegetation == null) {
            GD.PushError("VEGETATION_RENDER_FAIL: VegetationRenderer.Attach returned null");
            return;
        }

        int multiMeshCount = 0;
        int instanceTotal = 0;
        int modelAabbOk = 0;
        int transformOk = 0;
        int tintOk = 0;
        float halfArea = AreaSize * 0.5f + 0.001f;
        // The dummy headless renderer does not expose MultiMesh custom-data readback, so the CPU-side
        // tint check is meaningless there (the real GPU path is covered by the screenshot capture).
        bool tintCheckAvailable = !DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase);

        Walk(_vegetation);
        int expectedModels = TestModels.Length;
        bool ok = multiMeshCount > 0 && instanceTotal == _instances.Count
                  && multiMeshCount == expectedModels && modelAabbOk == multiMeshCount
                  && transformOk == instanceTotal && (!tintCheckAvailable || tintOk == instanceTotal);

        string tintField = tintCheckAvailable ? $"tintOk={tintOk}/{instanceTotal}" : "tintOk=skipped(headless)";
        GD.Print($"VEGETATION_RENDER_CHECK multiMeshes={multiMeshCount} instances={instanceTotal} " +
                 $"expectedInstances={_instances.Count} aabbOk={modelAabbOk}/{multiMeshCount} " +
                 $"transformOk={transformOk}/{instanceTotal} {tintField}");

        if (ok) {
            GD.Print($"VEGETATION_RENDER_OK n={instanceTotal} models={multiMeshCount}");
        } else {
            GD.PushError($"VEGETATION_RENDER_FAIL n={instanceTotal} models={multiMeshCount} " +
                         $"(expected n={_instances.Count} models={expectedModels})");
        }

        void Walk(Node node) {
            foreach (Node child in node.GetChildren()) {
                if (child is MultiMeshInstance3D { Multimesh: { } multiMesh } meshInstance) {
                    multiMeshCount++;
                    instanceTotal += multiMesh.InstanceCount;

                    Aabb aabb = multiMesh.Mesh?.GetAabb() ?? default;
                    float largestSide = MathF.Max(aabb.Size.X, MathF.Max(aabb.Size.Y, aabb.Size.Z));
                    bool aabbValid = largestSide > 0.05f && float.IsFinite(largestSide);
                    if (aabbValid) {
                        modelAabbOk++;
                    }

                    var material = meshInstance.MaterialOverride as ShaderMaterial;
                    Texture2D? texture = material != null ? ReadTexture(material) : null;
                    string albedoColor = DescribeColor(material);

                    // Instance transforms are parent-local; the scene root is at identity.
                    Transform3D instanceTransform = multiMesh.GetInstanceTransform(0);
                    Vector3 world = meshInstance.GlobalTransform * instanceTransform.Origin;
                    bool transformValid = MathF.Abs(world.Y) < 0.01f
                                          && MathF.Abs(world.X) <= halfArea
                                          && MathF.Abs(world.Z) <= halfArea;
                    if (transformValid) {
                        transformOk++;
                    }

                    Color custom = multiMesh.GetInstanceCustomData(0);
                    bool tintValid = custom.R >= 127f / 255f && custom.R <= 246f / 255f
                                     && custom.G == custom.R && custom.B == custom.R;
                    if (tintValid) {
                        tintOk++;
                    }

                    for (int i = 1; i < multiMesh.InstanceCount; i++) {
                        Vector3 p = meshInstance.GlobalTransform * multiMesh.GetInstanceTransform(i).Origin;
                        if (MathF.Abs(p.Y) < 0.01f && MathF.Abs(p.X) <= halfArea && MathF.Abs(p.Z) <= halfArea) {
                            transformOk++;
                        }

                        Color tint = multiMesh.GetInstanceCustomData(i);
                        if (tint.R >= 127f / 255f && tint.R <= 246f / 255f && tint.G == tint.R && tint.B == tint.R) {
                            tintOk++;
                        }
                    }

                    string textureInfo = texture != null
                        ? $"{texture.ResourceName}/{texture.GetWidth()}x{texture.GetHeight()}"
                        : "none";
                    GD.Print($"VEGETATION_RENDER_MODEL node={meshInstance.Name} instances={multiMesh.InstanceCount} " +
                             $"meshAabb={largestSide:F2}m tris={CountTriangles(multiMesh.Mesh)} " +
                             $"texture={textureInfo} albedo_color={albedoColor} " +
                             $"shader={material?.Shader?.ResourcePath ?? "none"}");
                }

                Walk(child);
            }
        }

        static int CountTriangles(Mesh? mesh) {
            if (mesh is not ArrayMesh arrayMesh) {
                return -1;
            }

            int triangles = 0;
            for (int surface = 0; surface < arrayMesh.GetSurfaceCount(); surface++) {
                Godot.Collections.Array arrays = arrayMesh.SurfaceGetArrays(surface);
                Variant indices = arrays[(int)Mesh.ArrayType.Index];
                if (indices.VariantType == Variant.Type.PackedInt32Array) {
                    triangles += indices.AsInt32Array().Length / 3;
                }
            }

            return triangles;
        }

        static string DescribeColor(ShaderMaterial? material) {
            if (material == null) {
                return "none";
            }

            Variant value = material.GetShaderParameter("albedo_color");
            return value.VariantType == Variant.Type.Color
                ? FormatColor(value.AsColor())
                : $"none({value.VariantType})";
        }

        static string FormatColor(Color color) =>
            $"({color.R:F2},{color.G:F2},{color.B:F2},{color.A:F2})";

        static Texture2D? ReadTexture(ShaderMaterial material) {
            Variant value = material.GetShaderParameter("albedo_texture");
            return value.VariantType == Variant.Type.Object ? value.As<Texture2D>() : null;
        }
    }

    void CaptureAndQuit() {
        _frames = -1000000; // never capture twice
        Image image = GetViewport().GetTexture().GetImage();
        string? directory = Path.GetDirectoryName(_capturePath);
        if (!string.IsNullOrEmpty(directory)) {
            try {
                Directory.CreateDirectory(directory);
            } catch (Exception e) {
                GD.PushWarning($"VegetationRenderTest: could not create capture directory '{directory}': {e.Message}");
            }
        }

        Error error = image.SavePng(_capturePath);
        GD.Print($"VEGETATION_RENDER_CAPTURE path={_capturePath} error={error} " +
                 $"size={image.GetWidth()}x{image.GetHeight()}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }

    static int ParseEnvInt(string name, int fallback) {
        string? value = OS.GetEnvironment(name).Trim();
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : fallback;
    }
}
