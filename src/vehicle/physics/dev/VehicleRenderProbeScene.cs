using System;
using BusDriver.World;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Dev probe for the "dark smears on the bus body" report: loads a Bus Driver vehicle through
/// <see cref="VehicleLoader"/> on a flat plane, parks a fixed rear-three-quarter camera on it and
/// captures PNGs. Every lighting / material term that could darken the body can be switched off from
/// the environment so an A/B series isolates the culprit:
///
/// <list type="bullet">
/// <item><c>BUSDRIVER_RENDER_PROBE=1</c> — required opt-in for the scene to do anything;</item>
/// <item><c>BUSDRIVER_RENDER_PROBE_SII</c> — vehicle SII (default <c>/vehicle/driveable/XMQ61271.sii</c>);</item>
/// <item><c>BUSDRIVER_RENDER_PROBE_CAPTURE</c> + <c>_FRAMES</c> — PNG output and frame number;</item>
/// <item><c>BUSDRIVER_RENDER_PROBE_SSAO=0</c>, <c>_SDFGI=0</c>, <c>_SPECULAR_MASK=0</c>, <c>_SSR=0</c>,
///       <c>_SUN_SHADOW=0</c>, <c>_VERTEX_COLOR=0</c>, <c>_LEGACY_ENV=1</c> — A/B switches.</item>
/// </list>
/// </summary>
public partial class VehicleRenderProbeScene : Node3D {
    Camera3D _camera = null!;
    Node3D _vehicle = null!;
    string? _capture;
    int _captureFrames = 60;
    int _frames;

    static string Env(string name) => System.Environment.GetEnvironmentVariable(name) ?? "";

    public override void _Ready() {
        if (Env("BUSDRIVER_RENDER_PROBE") != "1") {
            GetTree().Quit(0);
            return;
        }

        string sii = Env("BUSDRIVER_RENDER_PROBE_SII");
        if (string.IsNullOrWhiteSpace(sii)) {
            sii = "/vehicle/driveable/XMQ61271.sii";
        }
        if (Env("BUSDRIVER_RENDER_PROBE_VERTEX_COLOR") == "0") {
            GraphicsSettings.UseVertexColor = false;
        }
        if (Env("BUSDRIVER_RENDER_PROBE_SPECULAR_MASK") == "0") {
            GraphicsSettings.AlphaSpecularMask = false;
        }
        if (Env("BUSDRIVER_RENDER_PROBE_LEGACY_ENV") == "1") {
            GraphicsSettings.StyleLegacyEnv = true;
        }
        _capture = Env("BUSDRIVER_RENDER_PROBE_CAPTURE");
        if (!string.IsNullOrWhiteSpace(_capture)) {
            _capture = _capture.Trim();
            if (int.TryParse(Env("BUSDRIVER_RENDER_PROBE_FRAMES"), out int frames) && frames > 0) {
                _captureFrames = frames;
            }
        }

        DirectionalLight3D sun = OutdoorSceneLighting.CreateSun();
        Vector3 sunRot = ParseVector(Env("BUSDRIVER_RENDER_PROBE_SUN_ROT"), new Vector3(-55f, -35f, 0f));
        sun.RotationDegrees = sunRot;
        Vector3 sunDir = ParseVector(Env("BUSDRIVER_RENDER_PROBE_SUN_DIR"), Vector3.Zero);
        if (sunDir != Vector3.Zero) {
            sun.LookAtFromPosition(Vector3.Zero, sunDir.Normalized(), Vector3.Up);
        }
        if (Env("BUSDRIVER_RENDER_PROBE_SUN_SHADOW") == "0") {
            sun.ShadowEnabled = false;
        }
        AddChild(sun);
        GD.Print($"[RenderProbe] sun rot={sunRot} dir={(sunDir == Vector3.Zero ? Vector3.Zero : sunDir.Normalized())} " +
                 $"ray={-sun.GlobalTransform.Basis.Z}");

        WorldEnvironment world = OutdoorSceneLighting.CreateWorldEnvironment();
        if (Env("BUSDRIVER_RENDER_PROBE_SSAO") == "0") {
            world.Environment.SsaoEnabled = false;
        }
        if (Env("BUSDRIVER_RENDER_PROBE_SDFGI") == "0") {
            world.Environment.SdfgiEnabled = false;
        }
        if (Env("BUSDRIVER_RENDER_PROBE_SSR") == "0") {
            world.Environment.SsrEnabled = false;
        }
        AddChild(world);

        var ground = new MeshInstance3D {
            Name = "ProbeGround",
            Mesh = new PlaneMesh { Size = new Vector2(400f, 400f) },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.32f, 0.33f, 0.31f) },
        };
        AddChild(ground);

        _vehicle = VehicleLoader.LoadFromSii(sii, this, groundY: 0f, readPlayerInput: false);
        GD.Print($"[RenderProbe] sii={sii} vehicle={_vehicle.Name}");

        if (Env("BUSDRIVER_RENDER_PROBE_MESHES") == "1") {
            DumpMeshes(_vehicle);
        }

        _camera = new Camera3D { Name = "ProbeCamera", Current = true, Fov = 55f };
        AddChild(_camera);

        Aabb box = WorldAabb(_vehicle, out int meshCount);
        Vector3 center = box.GetCenter();
        Vector3 size = box.Size;
        GD.Print($"[RenderProbe] worldAabb center={center} size={size} meshes={meshCount}");

        Vector3 offset = ParseVector(Env("BUSDRIVER_RENDER_PROBE_CAM"), Vector3.Zero);
        Vector3 targetLocal = ParseVector(Env("BUSDRIVER_RENDER_PROBE_TARGET"), Vector3.Zero);
        if (offset == Vector3.Zero) {
            // Rear three-quarter: behind (-Z), left (-X), a little above the waistline.
            offset = new Vector3(-size.X * 0.55f, size.Y * 0.42f, -(size.Z * 0.55f + 3.5f));
        }
        if (targetLocal == Vector3.Zero) {
            targetLocal = center + new Vector3(0f, size.Y * 0.05f, 0f);
        }
        _camera.GlobalPosition = center + offset;
        _camera.LookAtFromPosition(_camera.GlobalPosition, targetLocal, Vector3.Up);
        GD.Print($"[RenderProbe] cam={_camera.GlobalPosition} target={targetLocal}");
    }

    public override void _Process(double delta) {
        if (_capture == null) {
            return;
        }
        _frames++;
        if (_frames < _captureFrames) {
            return;
        }
        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(_capture);
        GD.Print($"[RenderProbe] capture={_capture} error={error} frames={_frames}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }

    static void DumpMeshes(Node root) {
        var stack = new System.Collections.Generic.Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0) {
            Node node = stack.Pop();
            if (node is MeshInstance3D { Mesh: not null } mesh) {
                Material? mat = mesh.MaterialOverride ?? mesh.Mesh.SurfaceGetMaterial(0);
                string name = mat?.ResourceName ?? "?";
                Aabb world = mesh.GlobalTransform * mesh.Mesh.GetAabb();
                GD.Print($"[Mesh] {mesh.Name} mat={name} center={world.GetCenter()} size={world.Size}");
            }
            foreach (Node child in node.GetChildren()) {
                stack.Push(child);
            }
        }
    }

    static Aabb WorldAabb(Node root, out int meshCount) {
        meshCount = 0;
        Aabb box = new();
        bool has = false;
        var stack = new System.Collections.Generic.Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0) {
            Node node = stack.Pop();
            if (node is MeshInstance3D { Mesh: not null } mesh && mesh.IsVisibleInTree()) {
                Aabb local = mesh.Mesh.GetAabb();
                Aabb world = mesh.GlobalTransform * local;
                box = has ? box.Merge(world) : world;
                has = true;
                meshCount++;
            }
            foreach (Node child in node.GetChildren()) {
                stack.Push(child);
            }
        }
        return has ? box : new Aabb(new Vector3(-3f, 0f, -6f), new Vector3(6f, 4f, 12f));
    }

    static Vector3 ParseVector(string text, Vector3 fallback) {        if (string.IsNullOrWhiteSpace(text)) {
            return fallback;
        }
        string[] parts = text.Split(',');
        if (parts.Length < 3 ||
            !float.TryParse(parts[0], out float x) ||
            !float.TryParse(parts[1], out float y) ||
            !float.TryParse(parts[2], out float z)) {
            return fallback;
        }
        return new Vector3(x, y, z);
    }
}
