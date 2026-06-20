using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Shared helpers to build a simple test environment (ground, ramp, kerb, lighting) and a chase
/// camera, so the dev scenes can be tiny .tscn files that just attach a builder script.
/// </summary>
public static class VehicleTestWorld {
    public static void BuildEnvironment(Node parent) {
        // Lighting + sky.
        var light = new DirectionalLight3D {
            Name = "Sun",
            RotationDegrees = new Vector3(-55f, -45f, 0f),
            ShadowEnabled = true,
        };
        parent.AddChild(light);

        var env = new WorldEnvironment {
            Name = "WorldEnvironment",
            Environment = new Godot.Environment {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
                AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            },
        };
        parent.AddChild(env);

        // Flat ground.
        var ground = new StaticBody3D { Name = "Ground" };
        parent.AddChild(ground);
        var groundShape = new CollisionShape3D {
            Shape = new BoxShape3D { Size = new Vector3(400f, 1f, 400f) },
            Position = new Vector3(0f, -0.5f, 0f),
        };
        ground.AddChild(groundShape);
        var groundMesh = new MeshInstance3D {
            Mesh = new PlaneMesh { Size = new Vector2(400f, 400f) },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.35f, 0.37f, 0.35f) },
        };
        ground.AddChild(groundMesh);

        // A ramp to exercise suspension and the cylindrical contact model.
        AddBox(parent, "Ramp", new Vector3(0f, 0f, -40f), new Vector3(8f, 1.0f, 12f),
            new Vector3(-12f, 0f, 0f), new Color(0.5f, 0.45f, 0.4f));

        // A kerb / step that a single downward ray would mis-handle but a swept tire rolls over.
        AddBox(parent, "Kerb", new Vector3(10f, 0.12f, -10f), new Vector3(6f, 0.24f, 2f),
            Vector3.Zero, new Color(0.55f, 0.5f, 0.5f));

        // A few scattered bumps.
        for (int i = 0; i < 4; i++) {
            AddBox(parent, $"Bump{i}", new Vector3(-10f - i * 3f, 0.08f, 5f + i * 4f),
                new Vector3(1.5f, 0.16f, 1.5f), new Vector3(0f, 25f * i, 0f), new Color(0.5f, 0.5f, 0.45f));
        }
    }

    private static void AddBox(Node parent, string name, Vector3 pos, Vector3 size, Vector3 rotDeg, Color color) {
        var body = new StaticBody3D { Name = name, Position = pos, RotationDegrees = rotDeg };
        parent.AddChild(body);
        body.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = size } });
        body.AddChild(new MeshInstance3D {
            Mesh = new BoxMesh { Size = size },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = color },
        });
    }
}
