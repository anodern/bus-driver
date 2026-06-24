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
        var entry = BusStopDefLoader.GetModel(stopNum);
        if (entry == null || entry.IsInvisibleMarker) {
            return;
        }

        string platePath = entry.ResolvePlatePmdPath(active: false);
        if (!string.IsNullOrWhiteSpace(platePath)) {
            var platePivot = new Node3D {
                Name = "plate_pivot",
                RotationDegrees = new Vector3(0f, MbdModelSpawner.BusStopPlateYawDegrees, 0f),
            };
            root.AddChild(platePivot);
            TryAttachMesh(platePivot, platePath, lookIndex: 0, includeCollision: false, $"plate_{originIndex}", out _);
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
