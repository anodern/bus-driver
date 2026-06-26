using System;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>Dev probe: verify CityRoad sidewalk MeshInstance3D nodes are created.</summary>
public static class RoadMeshProbe {
    public static void Run(MbdFile mbd, uint maxSamples = 0) {
        RoadDefLoader.EnsureLoaded();
        TerrainDefLoader.EnsureLoaded();
        RailingDefLoader.EnsureLoaded();

        int built = 0, expectSideL = 0, expectSideR = 0, nodeSideL = 0, nodeSideR = 0, emptySideL = 0, emptySideR = 0;

        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }
            if (GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain)) {
                continue;
            }
            if (!GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.CityRoad)) {
                continue;
            }

            bool wantL = road.SidewalkWidthL > 0f;
            bool wantR = road.SidewalkWidthR > 0f;
            if (wantL) {
                expectSideL++;
            }
            if (wantR) {
                expectSideR++;
            }

            if (maxSamples > 0 && built >= maxSamples) {
                continue;
            }

            var root = RoadMeshGenerator.BuildRoadSegment(mbd, road, i);
            if (root == null) {
                GD.PrintErr($"RoadMeshProbe origin={i}: BuildRoadSegment returned null");
                continue;
            }

            built++;

            var meshL = FindRoadMesh(root, "sidewalkL");
            var meshR = FindRoadMesh(root, "sidewalkR");

            if (wantL) {
                if (meshL == null) {
                    GD.PrintErr(
                        $"RoadMeshProbe origin={i}: missing sidewalkL MeshInstance3D, children=[{string.Join(',', root.GetChildren().Select(c => c.Name))}]");
                } else {
                    nodeSideL++;
                    if (CountMeshVertices(meshL.Mesh) == 0) {
                        emptySideL++;
                        GD.PrintErr($"RoadMeshProbe origin={i}: sidewalkL mesh has 0 vertices");
                    }
                }
            }

            if (wantR) {
                if (meshR == null) {
                    GD.PrintErr($"RoadMeshProbe origin={i}: missing sidewalkR MeshInstance3D");
                } else {
                    nodeSideR++;
                    if (CountMeshVertices(meshR.Mesh) == 0) {
                        emptySideR++;
                        GD.PrintErr($"RoadMeshProbe origin={i}: sidewalkR mesh has 0 vertices");
                    }
                }
            }

            root.QueueFree();
        }

        GD.Print(
            $"RoadMeshProbe: built={built} expectSideL={expectSideL} nodeSideL={nodeSideL} emptySideL={emptySideL} " +
            $"expectSideR={expectSideR} nodeSideR={nodeSideR} emptySideR={emptySideR}");
    }

    static MeshInstance3D? FindRoadMesh(Node3D roadRoot, string name) {
        foreach (var child in roadRoot.GetChildren()) {
            if (child is MeshInstance3D meshInstance && child.Name == name) {
                return meshInstance;
            }
        }
        return null;
    }

    static int CountMeshVertices(Mesh? mesh) {
        if (mesh == null || mesh.GetSurfaceCount() == 0) {
            return 0;
        }
        var arrays = mesh.SurfaceGetArrays(0);
        if (arrays.Count <= (int)Mesh.ArrayType.Vertex) {
            return 0;
        }
        return arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array().Length;
    }
}
