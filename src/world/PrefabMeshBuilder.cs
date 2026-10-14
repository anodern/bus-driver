using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>Builds procedural junction road surfaces from PDD lane curves.</summary>
public static class PrefabMeshBuilder {
    public const string ProceduralRootName = "pdd_roads";

    const float RoadHalfWidth = 3.5f;

    public static void Build(Node3D meshParent, PddFile pdd, uint matNum = 0) {
        var existing = meshParent.GetNodeOrNull(ProceduralRootName);
        existing?.QueueFree();

        var acc = new MeshAccumulator();
        for (int i = 0; i < pdd.curve.Length; i++) {
            var samples = PddCurveSampler.SampleCurve(pdd.curve[i]);
            if (samples == null || samples.Count < 2) {
                continue;
            }

            AppendRoadStrip(acc, samples);
        }

        BuildNodeConnectors(acc, pdd);

        if (acc.VertexCount < 4 || acc.IndexCount < 6) {
            return;
        }

        var root = new Node3D { Name = ProceduralRootName };
        meshParent.AddChild(root);

        var mesh = acc.BuildArrayMesh();
        var body = new StaticBody3D {
            Name = "pdd_road_surface",
            CollisionLayer = WorldPhysicsLayers.Road,
            CollisionMask = 0,
        };
        body.AddChild(new CollisionShape3D {
            Shape = RoadCollisionBuilder.CreateConcaveShape(mesh),
        });

        var meshInstance = new MeshInstance3D {
            Mesh = mesh,
            GIMode = GeometryInstance3D.GIModeEnum.Static,
        };

        var matPath = RoadDefLoader.GetRoadMaterialPath(matNum);
        if (!string.IsNullOrEmpty(matPath)) {
            try {
                meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
            } catch {
                // fallback below
            }
        }

        meshInstance.MaterialOverride ??= new StandardMaterial3D {
            AlbedoColor = new Color(0.35f, 0.35f, 0.38f),
        };

        body.AddChild(meshInstance);
        root.AddChild(body);
    }

    static void BuildNodeConnectors(MeshAccumulator acc, PddFile pdd) {
        for (int nodeIndex = 0; nodeIndex < pdd.node.Length; nodeIndex++) {
            var node = pdd.node[nodeIndex];
            for (int slot = 0; slot < 8; slot++) {
                int inIdx = node.inLane[slot];
                int outIdx = node.outLane[slot];
                if (inIdx < 0 || inIdx >= pdd.curveCount || outIdx < 0 || outIdx >= pdd.curveCount || inIdx == outIdx) {
                    continue;
                }

                var samples = PddCurveSampler.SampleNodeConnector(node, pdd.curve[inIdx], pdd.curve[outIdx]);
                if (samples == null || samples.Count < 2) {
                    continue;
                }

                AppendRoadStrip(acc, samples);
            }
        }
    }

    static void AppendRoadStrip(MeshAccumulator acc, IReadOnlyList<Vector3> points) {
        for (int i = 0; i < points.Count; i++) {
            var fwd = ComputeForward(points, i);
            var right = ComputeRight(fwd);
            var center = points[i];
            acc.Add(center - RoadHalfWidth * right);
            acc.Add(center + RoadHalfWidth * right);
            acc.AddUv(new Vector2(0f, i * 0.25f));
            acc.AddUv(new Vector2(1f, i * 0.25f));

            if (i == 0) {
                continue;
            }

            int cur = i * 2;
            int prev = cur - 2;
            acc.AddTriangle(prev, cur, cur + 1);
            acc.AddTriangle(prev, cur + 1, prev + 1);
        }
    }

    static Vector3 ComputeForward(IReadOnlyList<Vector3> points, int index) {
        if (points.Count < 2) {
            return Vector3.Forward;
        }

        if (index == 0) {
            return (points[1] - points[0]).Normalized();
        }

        if (index == points.Count - 1) {
            return (points[index] - points[index - 1]).Normalized();
        }

        return (points[index + 1] - points[index - 1]).Normalized();
    }

    static Vector3 ComputeRight(Vector3 forward) {
        var flat = new Vector3(forward.X, 0f, forward.Z);
        if (flat.LengthSquared() < 1e-8f) {
            return Vector3.Right;
        }

        flat = flat.Normalized();
        return new Vector3(-flat.Z, 0f, flat.X);
    }
}
