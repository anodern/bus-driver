using System;
using BusDriver.Core;
using Godot;

namespace BusDriver;

/// <summary>
/// Dev scene that loads a Scania TDS (2012) cabin model straight out of the mounted game data
/// (<c>BUS_DRIVER_BASE</c> = Scania install, or <c>--path</c> next to a Scania install) and builds it
/// with <see cref="PmgMeshBuilder"/>. Proves the versioned PMD/PMG + material chain end to end.
/// </summary>
public partial class ScaniaTruckTestScene : Node3D {
    const string DefaultPmd = "/vehicle/truck/scania_rcab_2009/truck.pmd";

    [Export] public string PmdPath = DefaultPmd;
    [Export] public string SelftestEnvironmentVariable = "BUSDRIVER_SCANIA_SELFTEST";
    [Export] public string CaptureEnvironmentVariable = "BUSDRIVER_SCANIA_CAPTURE";

    Node3D _model;
    Camera3D _camera;
    int _frames;
    bool _finished;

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

        BuildModel();
        FrameCamera();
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
        // Scania/SCS models face -Z in model space, so stand in front of the cab (+X for a 3/4 view).
        _camera.GlobalPosition = center + new Vector3(1.5f, 0.85f, -2.6f).Normalized() * radius * 1.9f;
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
