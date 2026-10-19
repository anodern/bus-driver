using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using BusDriver.World;

namespace BusDriver;

/// <summary>
/// Whole-map idle audit for road signs: loads every chunk with only road/sign spawning enabled, then
/// checks that every <c>fall = true</c> sign rigid body stayed asleep and kept its authored transform.
///
/// This is the regression for the "lamps tip over / fall off the viaduct at spawn" bug: with spawn-time
/// sleep they must not move until something hits them. Run headless:
/// <c>godot --headless scenes/dev/SignIdleAudit.tscn</c>; exit code 0 = PASS.
/// </summary>
public partial class SignIdleAuditScene : Node3D {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public int MaxLoadFrames = 3000;
    [Export] public int IdleFrames = 150;

    public override async void _Ready() {
        var mapRoot = new Node3D { Name = "MapRoot" };
        AddChild(mapRoot);
        var camera = new Camera3D {
            Name = "Camera3D",
            Position = new Vector3(0f, 40f, 80f),
            Current = true,
        };
        AddChild(camera);

        bool fullWorld = System.Environment.GetEnvironmentVariable("BUSDRIVER_SIGN_AUDIT_FULL") == "1";
        var manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
            MapRootPath = new NodePath("../MapRoot"),
            CameraPath = new NodePath("../Camera3D"),
            SpawnPrefabs = fullWorld,
            SpawnModels = fullWorld,
            SpawnBuildings = fullWorld,
            SpawnMovers = fullWorld,
            SpawnSigns = true,
            SpawnAllChunksOnReady = true,
        };
        AddChild(manager);
        GD.Print($"SignIdleAudit: fullWorld={fullWorld}");

        // Wait until the all-chunks loader stops making progress (origin count and chunk count stable).
        int lastOrigins = -1;
        int lastChunks = -1;
        int stableFrames = 0;
        for (int frame = 0; frame < MaxLoadFrames; frame++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (manager.LoadedOriginCount == lastOrigins && manager.LoadedChunkCount == lastChunks) {
                stableFrames++;
                if (stableFrames >= 45 && manager.LoadedChunkCount > 0) {
                    break;
                }
            } else {
                lastOrigins = manager.LoadedOriginCount;
                lastChunks = manager.LoadedChunkCount;
                stableFrames = 0;
            }
        }
        GD.Print($"SignIdleAudit: loaded origins={manager.LoadedOriginCount} chunks={manager.LoadedChunkCount}");

        var bodies = new List<RigidBody3D>();
        CollectFallBodies(mapRoot, bodies);
        if (bodies.Count == 0) {
            GD.PrintErr("SignIdleAudit: no sign rigid bodies found");
            GetTree().Quit(1);
            return;
        }

        int awake = 0;
        foreach (var body in bodies) {
            if (!body.Sleeping) {
                awake++;
                if (awake <= 10) {
                    GD.PrintErr($"SignIdleAudit: '{body.Name}' is awake at spawn " +
                                $"(pos={body.GlobalPosition})");
                }
            }
        }
        GD.Print($"SignIdleAudit: fallBodies={bodies.Count} awakeAtSpawn={awake}");

        var before = new Transform3D[bodies.Count];
        for (int i = 0; i < bodies.Count; i++) {
            before[i] = bodies[i].GlobalTransform;
        }

        for (int frame = 0; frame < IdleFrames; frame++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        int drifted = 0;
        int wokeLater = 0;
        float worstDrift = 0f;
        for (int i = 0; i < bodies.Count; i++) {
            if (!GodotObject.IsInstanceValid(bodies[i])) {
                continue;
            }
            float drift = bodies[i].GlobalPosition.DistanceTo(before[i].Origin);
            worstDrift = Mathf.Max(worstDrift, drift);
            if (drift > 0.02f) {
                drifted++;
                if (drifted <= 10) {
                    GD.PrintErr($"SignIdleAudit: '{bodies[i].Name}' drifted {drift:F3} m while idle " +
                                $"(pos={bodies[i].GlobalPosition})");
                }
            }
            if (!bodies[i].Sleeping) {
                wokeLater++;
            }
        }
        GD.Print($"SignIdleAudit: idleFrames={IdleFrames} drifted={drifted} wokeLater={wokeLater} " +
                 $"worstDrift={worstDrift:F3}");

        int failed = awake + drifted;
        if (wokeLater > 0) {
            GD.PrintErr($"SignIdleAudit: {wokeLater} fall bodies woke without being hit");
            failed += wokeLater;
        }
        GD.Print(failed == 0 ? "SignIdleAudit PASS" : $"SignIdleAudit FAIL ({failed})");
        GetTree().Quit(failed == 0 ? 0 : 1);
    }

    static void CollectFallBodies(Node node, List<RigidBody3D> bodies) {
        if (node is RigidBody3D body && body.Name.ToString().StartsWith("sign_", StringComparison.Ordinal)) {
            bodies.Add(body);
        }
        foreach (var child in node.GetChildren()) {
            CollectFallBodies(child, bodies);
        }
    }
}
