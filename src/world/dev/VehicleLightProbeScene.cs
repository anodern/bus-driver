using Godot;
using BusDriver.Core.fs;
using BusDriver.Vehicle;
using BusDriver.World;

namespace BusDriver;

/// <summary>
/// Dev scene: night-lighting probe for the player bus. Applies a night <c>sun_data</c>/<c>sky_data</c>
/// preset (sun8/sky08 by default), loads one driveable bus on a flat ground plane with a backdrop wall,
/// and renders the vehicle lights (headlight beams + tail lights) for a screenshot.
///
/// <para>Run without <c>--headless</c>:
/// <c>BUSDRIVER_VEHICLELIGHT_CAPTURE=&lt;png&gt; godot --path . scenes/dev/VehicleLightProbe.tscn</c>.
/// Optional: <c>BUSDRIVER_VEHICLE_SII</c>, <c>BUSDRIVER_SUN</c>/<c>BUSDRIVER_SKY</c>, <c>BUSDRIVER_LAMPS</c>,
/// <c>BUSDRIVER_HEADLIGHTS</c>.</para>
/// </summary>
public partial class VehicleLightProbeScene : Node3D {
    [Export] public string SiiPath = "/vehicle/driveable/XMQ61271.sii";
    [Export] public int SunIndex = 8;
    [Export] public int SkyIndex = 8;

    public override void _Ready() {
        string? siiOverride = System.Environment.GetEnvironmentVariable("BUSDRIVER_VEHICLE_SII");
        if (!string.IsNullOrWhiteSpace(siiOverride)) {
            SiiPath = siiOverride;
        }
        SiiPath = NormalizeSiiPath(SiiPath);
        if (int.TryParse(System.Environment.GetEnvironmentVariable("BUSDRIVER_SUN"), out int sunOverride)) {
            SunIndex = sunOverride;
        }
        if (int.TryParse(System.Environment.GetEnvironmentVariable("BUSDRIVER_SKY"), out int skyOverride)) {
            SkyIndex = skyOverride;
        }

        // Night preset from the shipped tables.
        if (SunSkyDatabase.TryGetSun(SunIndex, out SunDef sun) && SunSkyDatabase.TryGetSky(SkyIndex, out SkyDef sky)) {
            MaterialGlobals.SetSunSky(sun, sky);
            MaterialGlobals.NightBlend = sun.Night ? 1f : 0f;
            MaterialGlobals.LampsOn = sun.Lamps;
        }
        EnvironmentLighting.Apply(this, SunIndex, SkyIndex);

        // Ground + backdrop wall so headlight beams/attenuation are visible.
        var groundMaterial = new StandardMaterial3D {
            AlbedoColor = new Color(0.18f, 0.18f, 0.19f).LinearToSrgb(),
            Roughness = 0.92f,
        };
        AddChild(new MeshInstance3D {
            Name = "Ground",
            Mesh = new PlaneMesh { Size = new Vector2(90f, 90f) },
            MaterialOverride = groundMaterial,
        });
        AddChild(new MeshInstance3D {
            Name = "Backdrop",
            Mesh = new BoxMesh { Size = new Vector3(26f, 5f, 0.6f) },
            Position = new Vector3(0f, 2.5f, 24f),
            MaterialOverride = new StandardMaterial3D {
                AlbedoColor = new Color(0.22f, 0.21f, 0.2f).LinearToSrgb(),
                Roughness = 0.9f,
            },
        });
        // Visual PlaneMesh has no collision: add a static floor so the bus does not fall into the void.
        var floorBody = new StaticBody3D { Name = "FloorBody" };
        var floorShape = new CollisionShape3D {
            Shape = new BoxShape3D { Size = new Vector3(200f, 1f, 200f) },
            Position = new Vector3(0f, -0.5f, 0f),
        };
        floorBody.AddChild(floorShape);
        AddChild(floorBody);

        // Load one bus (no player input; it just stands there for the light probe).
        try {
            VehicleController vehicle = VehicleLoader.LoadFromSii(SiiPath, this, groundY: 0f, readPlayerInput: false);
            vehicle.Position = new Vector3(0f, vehicle.Position.Y, 0f);
            // Vehicle forward is +Z (headlights at z≈+7, beams toward +Z). Default camera is side-front
            // so both the bus body and the lit road ahead are visible.
            Vector3 cameraPosition = ParseEnvVector("BUSDRIVER_VEHICLE_CAMERA_POS", new Vector3(-11f, 5.2f, 4f));
            Vector3 cameraTarget = ParseEnvVector("BUSDRIVER_VEHICLE_CAMERA_TARGET", new Vector3(0f, 1.0f, 16f));
            var camera = new Camera3D {
                Name = "Camera3D",
                Position = cameraPosition,
                Fov = 58f,
                Current = true,
            };
            AddChild(camera);
            camera.LookAt(cameraTarget, Vector3.Up);
            GD.Print($"VehicleLightProbe: bus={SiiPath} lamps={MaterialGlobals.LampsOn} " +
                     $"vehiclePos={vehicle.GlobalPosition}");
            DumpLights(this, 0);
        } catch (System.Exception e) {
            GD.PushError($"VehicleLightProbe: vehicle load failed ({SiiPath}): {e.Message}");
        }

        var hud = new Label { Name = "Hud", OffsetLeft = 12f, OffsetTop = 10f };
        hud.Text = $"Vehicle light probe\nsii={SiiPath}\nsun={SunIndex} sky={SkyIndex} lamps={MaterialGlobals.LampsOn}";
        AddChild(hud);

        string? capturePath = System.Environment.GetEnvironmentVariable("BUSDRIVER_VEHICLELIGHT_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capturePath)) {
            _ = CaptureAndQuit(capturePath);
        }
    }

    static Vector3 ParseEnvVector(string name, Vector3 fallback) {
        string? value = System.Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) {
            return fallback;
        }
        string[] parts = value.Split(',');
        if (parts.Length != 3
            || !float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z)) {
            return fallback;
        }
        return new Vector3(x, y, z);
    }

    static void DumpLights(Node node, int depth) {
        foreach (Node child in node.GetChildren()) {
            if (child is Light3D light) {
                string extra = light is SpotLight3D spot ? $" spotRange={spot.SpotRange:F1} angle={spot.SpotAngle:F1}" : "";
                GD.Print($"  LIGHT {light.Name} type={light.GetType().Name} visible={light.Visible} " +
                         $"energy={light.LightEnergy:F2} pos={light.GlobalPosition}{extra}");
            }
            if (depth < 8) {
                DumpLights(child, depth + 1);
            }
        }
    }

    static string NormalizeSiiPath(string path) {
        string p = (path ?? "").Trim().Replace('\\', '/');
        if (p.Length == 0) {
            return "/vehicle/driveable/XMQ61271.sii";
        }
        if (!p.StartsWith('/')) {
            p = "/" + p;
        }
        return p;
    }

    async System.Threading.Tasks.Task CaptureAndQuit(string capturePath) {
        for (int i = 0; i < 150; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(capturePath);
        GD.Print($"VEHICLELIGHT_CAPTURE path={capturePath} error={error}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }
}
