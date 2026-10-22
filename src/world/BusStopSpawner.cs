using System;
using System.Collections.Generic;
using BusDriver;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>Instantiates bus stop meshes and collision from bus_stop.def.</summary>
public static class BusStopSpawner {
    static readonly Dictionary<string, Node3D> Templates = new();

    public static void AttachTo(Node3D root, ushort stopNum, uint originIndex) {
        root.SetMeta(StopNumMeta, stopNum);

        var entry = BusStopDefLoader.GetModel(stopNum);
        if (entry == null || entry.IsInvisibleMarker) {
            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.ResolvePlatePmdPath(active: false))) {
            AttachPlate(root, entry, active: false);
        }

        if (!entry.HasModel) {
            return;
        }

        // Offset is along bus-stop local +Z (def "model offset"); negate to keep distance but place on road-right.
        var modelAnchor = new Node3D {
            Name = "model_anchor",
            Position = new Vector3(0f, 0f, -entry.ModelOffset),
        };
        root.AddChild(modelAnchor);

        bool usePmcCollision = entry.HasCollisionPmc;
        if (TryAttachMesh(modelAnchor, entry.ModelPmdPath, lookIndex: 0, includeCollision: !usePmcCollision,
                $"shelter_{originIndex}", out var modelInstance)) {
            if (!usePmcCollision) {
                ApplyTerrainCollisionLayer(modelInstance);
            }
            if (usePmcCollision) {
                TryAttachPmcCollision(modelAnchor, entry.CollisionPmcPath, originIndex);
            }
        }
    }

    /// <summary>
    /// Switches the ground plate of an already spawned bus stop between its active (orange stop
    /// area) and inactive variants. The original swaps these variants per target stop; the map
    /// spawner always builds the inactive one so the route scene can highlight the next stop.
    /// </summary>
    public static bool SetPlateActive(Node3D stopRoot, bool active) {
        if (!GodotObject.IsInstanceValid(stopRoot) || !stopRoot.HasMeta(StopNumMeta)) {
            return false;
        }

        ushort stopNum = (ushort)stopRoot.GetMeta(StopNumMeta).AsInt32();
        var entry = BusStopDefLoader.GetModel(stopNum);
        if (entry == null) {
            return false;
        }

        Node3D? platePivot = stopRoot.GetNodeOrNull<Node3D>("plate_pivot");
        bool hasInstance = platePivot != null && FindPlateInstance(platePivot) != null;
        bool currentlyActive = platePivot != null && platePivot.HasMeta(PlateActiveMeta)
            && platePivot.GetMeta(PlateActiveMeta).AsBool();
        if (hasInstance && currentlyActive == active) {
            return true;
        }

        return AttachPlate(stopRoot, entry, active);
    }

    /// <summary>Returns true when the stop currently shows its active (orange) plate.</summary>
    public static bool IsPlateActive(Node3D stopRoot) {
        if (!GodotObject.IsInstanceValid(stopRoot)) {
            return false;
        }

        Node3D? platePivot = stopRoot.GetNodeOrNull<Node3D>("plate_pivot");
        return platePivot != null && platePivot.HasMeta(PlateActiveMeta)
            && platePivot.GetMeta(PlateActiveMeta).AsBool();
    }

    const string StopNumMeta = "bus_stop_num";
    const string PlateActiveMeta = "plate_active";
    const string PlateInstanceName = "plate_instance";

    static bool AttachPlate(Node3D root, BusStopDefEntry entry, bool active) {
        string platePath = entry.ResolvePlatePmdPath(active);
        Node3D? platePivot = root.GetNodeOrNull<Node3D>("plate_pivot");
        if (platePivot == null) {
            platePivot = new Node3D {
                Name = "plate_pivot",
                RotationDegrees = new Vector3(0f, MbdModelSpawner.BusStopPlateYawDegrees, 0f),
            };
            root.AddChild(platePivot);
        }

        Node3D? existing = FindPlateInstance(platePivot);
        if (string.IsNullOrWhiteSpace(platePath)) {
            RemovePlateInstance(platePivot, existing);
            platePivot.SetMeta(PlateActiveMeta, false);
            return false;
        }

        RemovePlateInstance(platePivot, existing);
        bool attached = TryAttachMesh(platePivot, platePath, lookIndex: 0, includeCollision: false,
            PlateInstanceName, out _);
        platePivot.SetMeta(PlateActiveMeta, attached && active);
        if (active) {
            // The stop node's stored Y is below the road surface (the original projects the plate as a
            // decal); lift the pivot onto the ground so the orange area is not hidden under the road.
            AlignPlateToGround(root, platePivot);
        } else {
            platePivot.Position = Vector3.Zero;
        }
        return attached;
    }

    static void AlignPlateToGround(Node3D stopRoot, Node3D platePivot) {
        World3D? world = stopRoot.GetWorld3D();
        if (world == null) {
            platePivot.Position = new Vector3(platePivot.Position.X, 0.35f, platePivot.Position.Z);
            return;
        }

        Vector3 origin = stopRoot.GlobalPosition + new Vector3(0f, 3f, 0f);
        var query = PhysicsRayQueryParameters3D.Create(
            origin, origin + new Vector3(0f, -12f, 0f), WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;
        Godot.Collections.Dictionary hit = world.DirectSpaceState.IntersectRay(query);
        if (hit.Count > 0 && hit.TryGetValue("position", out Variant hitPosition)) {
            Vector3 position = platePivot.GlobalPosition;
            platePivot.GlobalPosition = new Vector3(position.X, hitPosition.AsVector3().Y + 0.02f, position.Z);
        } else {
            platePivot.Position = new Vector3(platePivot.Position.X, 0.35f, platePivot.Position.Z);
        }
    }

    static void RemovePlateInstance(Node3D platePivot, Node3D? instance) {
        if (instance == null) {
            return;
        }

        platePivot.RemoveChild(instance);
        instance.QueueFree();
    }

    static Node3D? FindPlateInstance(Node3D platePivot) {
        foreach (Node child in platePivot.GetChildren()) {
            if (child is Node3D child3D && child.Name.ToString().StartsWith("plate", StringComparison.Ordinal)) {
                return child3D;
            }
        }
        return null;
    }

    public static CollisionShape3D CreateTriggerShape(BusStopDefEntry? entry) {
        if (entry != null && entry.CheckpointRadius > 0.01f) {
            return new CollisionShape3D {
                Name = "checkpoint_shape",
                Shape = new CylinderShape3D {
                    Radius = entry.CheckpointRadius,
                    Height = 3f,
                },
                Position = new Vector3(0f, 1.5f, 0f),
            };
        }

        return new CollisionShape3D {
            Name = "stop_shape",
            Shape = new BoxShape3D { Size = new Vector3(4f, 2f, 8f) },
            Position = new Vector3(0f, 1f, 0f),
        };
    }

    public static void ClearTemplateCache() => Templates.Clear();

    static bool TryAttachMesh(
        Node3D parent,
        string pmdPath,
        int lookIndex,
        bool includeCollision,
        string instanceName,
        out Node3D instance) {
        instance = null!;
        string cacheKey = $"{pmdPath}|{lookIndex}|{(includeCollision ? 1 : 0)}";
        if (!Templates.TryGetValue(cacheKey, out var template)) {
            try {
                template = PmgMeshBuilder.Build(pmdPath, lookIndex, includeCollision: includeCollision);
                Templates[cacheKey] = template;
            } catch (Exception e) {
                CoreLog.Warn($"BusStop {instanceName} pmd={pmdPath}: {e.Message}");
                return false;
            }
        }

        instance = template.Duplicate() as Node3D;
        if (instance == null) {
            return false;
        }

        instance.Name = instanceName;
        parent.AddChild(instance);
        return true;
    }

    static void ApplyTerrainCollisionLayer(Node3D node) {
        if (node is StaticBody3D body) {
            body.CollisionLayer = WorldPhysicsLayers.Terrain;
            body.CollisionMask = 0;
        }

        foreach (Node child in node.GetChildren()) {
            if (child is Node3D child3D) {
                ApplyTerrainCollisionLayer(child3D);
            }
        }
    }

    static void TryAttachPmcCollision(Node3D parent, string pmcPath, uint originIndex) {
        try {
            var body = CreatePmcStaticBody(pmcPath, $"shelter_col_{originIndex}");
            parent.AddChild(body);
        } catch (Exception e) {
            CoreLog.Warn($"BusStop {originIndex} pmc={pmcPath}: {e.Message}");
        }
    }

    static StaticBody3D CreatePmcStaticBody(string pmcPath, string name) {
        var pmc = new PmcFile(pmcPath);
        var body = new StaticBody3D {
            Name = name,
            CollisionLayer = WorldPhysicsLayers.Terrain,
            CollisionMask = 0,
        };

        for (int i = 0; i < pmc.Collisions.Length; i++) {
            var block = pmc.Collisions[i];
            var rotation = block.Rotation;
            body.AddChild(new CollisionShape3D {
                Name = $"box_{i}",
                Shape = new BoxShape3D { Size = FsVec.ToGodot(block.Size) },
                Position = FsVec.ToGodot(block.Center),
                Quaternion = new Quaternion(rotation.x, rotation.y, rotation.z, rotation.w),
            });
        }

        return body;
    }
}
