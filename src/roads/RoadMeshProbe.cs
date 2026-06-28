using System;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>Dev probe: verify CityRoad sidewalk and road line overlay meshes.</summary>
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

    /// <summary>Verify road_lines overlay presence matches road_look_data line fields.</summary>
    public static void RunLineProbe(MbdFile mbd, uint maxSamples = 0) {
        RoadDefLoader.EnsureLoaded();

        int built = 0, expectLines = 0, nodeLines = 0, mismatch = 0, emptyLines = 0;
        string? lineMatPath = RoadDefLoader.GetLineMaterialPath();

        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }
            if (GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain)) {
                continue;
            }

            var look = RoadDefLoader.GetLook(road.roadNum);
            bool wantLines = RoadLineUvMapper.ShouldGenerateLines(look);
            if (wantLines) {
                expectLines++;
            }

            if (maxSamples > 0 && built >= maxSamples) {
                continue;
            }

            var root = RoadMeshGenerator.BuildRoadSegment(mbd, road, i);
            if (root == null) {
                continue;
            }

            built++;
            var meshLines = FindRoadMesh(root, "road_lines");

            if (wantLines) {
                if (meshLines == null) {
                    mismatch++;
                    GD.PrintErr(
                        $"RoadLineProbe origin={i} roadNum={road.roadNum} look={look.name}: missing road_lines");
                } else {
                    nodeLines++;
                    if (CountMeshVertices(meshLines.Mesh) == 0) {
                        emptyLines++;
                        GD.PrintErr($"RoadLineProbe origin={i}: road_lines mesh has 0 vertices");
                    }
                    var mat = meshLines.MaterialOverride;
                    if (mat == null || (lineMatPath != null && mat.ResourceName != lineMatPath && !mat.ResourceName.Contains("lines"))) {
                        GD.PrintErr(
                            $"RoadLineProbe origin={i}: road_lines material unexpected name={mat?.ResourceName}");
                    }
                }
            } else if (meshLines != null) {
                mismatch++;
                GD.PrintErr(
                    $"RoadLineProbe origin={i} roadNum={road.roadNum} look={look.name}: unexpected road_lines");
            }

            root.QueueFree();
        }

        GD.Print(
            $"RoadLineProbe: built={built} expectLines={expectLines} nodeLines={nodeLines} " +
            $"mismatch={mismatch} emptyLines={emptyLines} lineMat={lineMatPath}");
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
