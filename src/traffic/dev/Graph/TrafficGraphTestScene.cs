using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.traffic.graph;
using Godot;

namespace BusDriver.Traffic.Dev.Graph;

/// <summary>
/// P1 lane-graph visualization + headless self-check.
///
/// <para>Loads <c>/map/bus1.mbd</c> through the VFS, bakes the static lane graph, runs the structural
/// audit, builds a colour-coded line mesh and (headless) asserts the graph/mesh invariants before
/// exiting. Non-headless runs drop the mesh into the scene with a framing camera.</para>
///
/// <para>Run: <c>godot --headless --fixed-fps 60 scenes/dev/TrafficGraphTest.tscn</c>. Prints
/// <c>TrafficGraphViz PASS/FAIL</c> and exits 0/1. Optional focus:
/// <c>BUSDRIVER_TRAFFIC_GRAPH_ORIGINS=1,2,3</c> draws only lanes whose source origin is listed;
/// <c>BUSDRIVER_TRAFFIC_GRAPH_STRIDE=2</c> decimates road polylines (default 2).</para>
/// </summary>
public partial class TrafficGraphTestScene : Node3D {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public int RoadSampleStride = 2;

    readonly List<string> _failures = [];
    int _checks;

    public override void _Ready() {
        int exitCode;
        try {
            exitCode = Run();
        } catch (Exception e) {
            GD.PrintErr("TrafficGraphViz: unhandled exception: " + e);
            _failures.Add("unhandled exception: " + e.Message);
            exitCode = 1;
        }

        GD.Print(_failures.Count == 0 ? "TrafficGraphViz PASS" : "TrafficGraphViz FAIL");
        GetTree().Quit(exitCode);
    }

    int Run() {
        bool headless = DisplayServer.GetName() == "headless";
        GD.Print($"TrafficGraphViz: start map={MapPath} headless={headless} stride={RoadSampleStride}");
        GamePaths.MountGameData();
        Check(GamePaths.ValidateBase(out _), "base mounted");
        var mbd = new MbdFile(MapPath);
        RoadDefLoader.EnsureLoaded();
        Cache.PreLoadPrefabDef();

        var buildWatch = System.Diagnostics.Stopwatch.StartNew();
        TrafficGraphBuildResult result = TrafficGraphBuilder.Build(mbd);
        buildWatch.Stop();
        TrafficLaneGraph graph = result.Graph;
        GD.Print($"TrafficGraphViz: build {buildWatch.ElapsedMilliseconds} ms lanes={graph.LaneCount} " +
                 $"samples={graph.Samples.Length} cells={graph.SpatialCellCount} version={graph.Version}");
        Check(graph.LaneCount > 1000, "graph has more than 1000 lanes");
        Check(graph.Samples.Length > 100000, "graph has more than 100000 samples");
        Check(result.Report.ZeroLengthLanes == 0, "no zero-length lanes");
        Check(result.Report.AmbiguousPorts == 0 && result.Report.UnmatchedPorts == 0,
            "no ambiguous/unmatched prefab ports");

        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(graph, result.Report);
        audit.Print();
        Check(audit.Pass, "structural audit passes");
        Check(audit.UnfindableLanes == 0, "spatial index finds every lane");

        IReadOnlySet<int>? focus = ParseFocusOrigins();
        CheckSamplesFinite(graph);

        var mesh = TrafficGraphDebugRenderer.BuildMesh(graph, focus, Math.Max(1, RoadSampleStride), out var stats);
        GD.Print($"TrafficGraphViz: mesh vertices={stats.VertexCount} segments={stats.Segments} " +
                 $"drawnLanes={stats.DrawnLanes} portMarkers={stats.PortMarkers} " +
                 $"road(enabled/forbidden)={stats.RoadEnabledSegments}/{stats.RoadForbiddenSegments} " +
                 $"connector(enabled/forbidden)={stats.ConnectorEnabledSegments}/{stats.ConnectorForbiddenSegments}");
        GD.Print($"TrafficGraphViz: focus={(focus == null ? "all" : string.Join(",", focus))} " +
                 $"aabbPos={stats.Aabb.Position} aabbSize={stats.Aabb.Size}");
        Check(stats.Segments > 0, "mesh has line segments");
        Check(stats.VertexCount == stats.Segments * 2 + stats.PortMarkers * 2, "mesh vertex count matches segments + port ticks");
        Check(stats.RoadEnabledSegments > 0, "some road lanes are drawn as enabled");
        Check(stats.ConnectorEnabledSegments > 0, "some connector lanes are drawn as enabled");
        Check(focus == null || stats.DrawnLanes > 0, "focus filter matched at least one lane");

        AddMesh(graph, mesh, stats, headless);
        return _failures.Count == 0 ? 0 : 1;
    }

    IReadOnlySet<int>? ParseFocusOrigins() {
        string raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_TRAFFIC_GRAPH_ORIGINS") ?? "";
        if (string.IsNullOrWhiteSpace(raw)) {
            return null;
        }

        var set = new HashSet<int>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (int.TryParse(part, out int origin) && origin >= 0) {
                set.Add(origin);
            }
        }

        if (set.Count == 0) {
            GD.Print($"TrafficGraphViz: ignoring invalid BUSDRIVER_TRAFFIC_GRAPH_ORIGINS='{raw}'");
            return null;
        }

        return set;
    }

    void CheckSamplesFinite(TrafficLaneGraph graph) {
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        ReadOnlySpan<LaneSample> samples = graph.Samples;
        int bad = 0;
        for (int i = 0; i < lanes.Length; i++) {
            Lane lane = lanes[i];
            if (lane.SampleCount < 2) {
                continue;
            }

            LaneSample first = samples[lane.FirstSample];
            LaneSample last = samples[lane.FirstSample + lane.SampleCount - 1];
            if (!GraphMath.IsFinite(first.Position) || !GraphMath.IsFinite(last.Position)
                || !GraphMath.IsFinite(first.Forward) || !GraphMath.IsFinite(last.Forward)) {
                bad++;
                if (bad <= 3) {
                    GD.PrintErr($"TrafficGraphViz: non-finite sample lane={lane.Id} s={first.S}..{last.S}");
                }
            }
        }

        Check(bad == 0, $"all lane endpoints finite (bad={bad})");
    }

    void AddMesh(TrafficLaneGraph graph, ArrayMesh mesh, TrafficGraphDebugRenderer.Stats stats, bool headless) {
        if (headless) {
            return;
        }

        if (stats.VertexCount == 0) {
            return;
        }

        var instance = new MeshInstance3D {
            Mesh = mesh,
            Name = "TrafficLaneGraphOverlay",
            CustomAabb = stats.Aabb.Grow(64f),
        };
        AddChild(instance);

        var camera = new Camera3D {
            Name = "GraphCamera",
            Fov = 70f,
            Far = 20000f,
            Current = true,
        };
        Vector3 center = stats.Aabb.GetCenter();
        float radius = MathF.Max(64f, stats.Aabb.Size.Length());
        camera.Position = center + new Vector3(radius * 0.55f, radius * 0.55f, radius * 0.75f);
        AddChild(camera);
        camera.LookAt(center, Vector3.Up);

        AddChild(new DirectionalLight3D {
            Name = "GraphSun",
            RotationDegrees = new Vector3(-55f, -35f, 0f),
            ShadowEnabled = false,
        });
    }

    void Check(bool condition, string what) {
        _checks++;
        if (!condition) {
            _failures.Add(what);
            GD.PrintErr("TrafficGraphViz check failed: " + what);
        }
    }
}
