using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.traffic.graph;
using Godot;

namespace BusDriver.Traffic.Dev.Graph;

/// <summary>
/// Builds a one-shot line overlay for a <see cref="TrafficLaneGraph"/>: one <see cref="ArrayMesh"/>
/// with one surface per semantic category so the graph can be eyeballed in the editor.
///
/// <para>Colours: road enabled = green, road AI-forbidden = dark grey, connector enabled = cyan,
/// connector AI-forbidden = red, port markers (connector start/end ticks) = yellow.</para>
/// </summary>
public static class TrafficGraphDebugRenderer {
    public sealed class Stats {
        public int Lanes;
        public int DrawnLanes;
        public int Segments;
        public int VertexCount;
        public int PortMarkers;
        public int RoadEnabledSegments;
        public int RoadForbiddenSegments;
        public int ConnectorEnabledSegments;
        public int ConnectorForbiddenSegments;
        public Vector3 Min = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        public Vector3 Max = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

        public Aabb Aabb => VertexCount > 0 ? new Aabb(Min, Max - Min) : new Aabb();
    }

    static readonly Color RoadEnabled = new(0.25f, 0.95f, 0.35f);
    static readonly Color RoadForbidden = new(0.38f, 0.38f, 0.40f);
    static readonly Color ConnectorEnabled = new(0.20f, 0.80f, 1.00f);
    static readonly Color ConnectorForbidden = new(1.00f, 0.28f, 0.22f);
    static readonly Color PortColor = new(1.00f, 0.90f, 0.15f);

    /// <summary>Builds the overlay mesh. <paramref name="focusOrigins"/> null = draw every lane.</summary>
    public static ArrayMesh BuildMesh(
        TrafficLaneGraph graph,
        IReadOnlySet<int>? focusOrigins,
        int roadSampleStride,
        out Stats stats) {
        if (graph == null) {
            throw new ArgumentNullException(nameof(graph));
        }

        if (roadSampleStride < 1) {
            roadSampleStride = 1;
        }

        stats = new Stats { Lanes = graph.LaneCount };
        var mesh = new ArrayMesh();
        var tool = new SurfaceTool();
        var vertices = new List<Vector3>(1024);
        var colors = new List<Color>(1024);

        EmitSurface(graph, mesh, tool, vertices, colors, focusOrigins, roadSampleStride, stats,
            LaneKind.Road, forbidden: false, RoadEnabled);
        EmitSurface(graph, mesh, tool, vertices, colors, focusOrigins, roadSampleStride, stats,
            LaneKind.Road, forbidden: true, RoadForbidden);
        EmitSurface(graph, mesh, tool, vertices, colors, focusOrigins, roadSampleStride, stats,
            LaneKind.Connector, forbidden: false, ConnectorEnabled);
        EmitSurface(graph, mesh, tool, vertices, colors, focusOrigins, roadSampleStride, stats,
            LaneKind.Connector, forbidden: true, ConnectorForbidden);
        EmitPorts(graph, mesh, tool, vertices, colors, focusOrigins, stats);
        return mesh;
    }

    static void EmitSurface(
        TrafficLaneGraph graph,
        ArrayMesh mesh,
        SurfaceTool tool,
        List<Vector3> vertices,
        List<Color> colors,
        IReadOnlySet<int>? focusOrigins,
        int roadSampleStride,
        Stats stats,
        LaneKind kind,
        bool forbidden,
        Color color) {
        vertices.Clear();
        colors.Clear();
        int segments = 0;
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        ReadOnlySpan<LaneSample> allSamples = graph.Samples;
        for (int i = 0; i < lanes.Length; i++) {
            Lane lane = lanes[i];
            if (lane.Kind != kind || lane.AiForbidden != forbidden || lane.SampleCount < 2) {
                continue;
            }

            if (focusOrigins != null && !focusOrigins.Contains(lane.SourceOrigin)) {
                continue;
            }

            ReadOnlySpan<LaneSample> samples = allSamples.Slice(lane.FirstSample, lane.SampleCount);
            int last = samples.Length - 1;
            int step = kind == LaneKind.Road ? roadSampleStride : 1;
            if (step >= samples.Length) {
                step = last;
            }

            stats.DrawnLanes++;
            int s = 0;
            for (; s + step <= last; s += step) {
                AppendSegment(samples[s].Position, samples[s + step].Position, vertices, colors, stats, color);
                segments++;
            }

            if (s < last) {
                AppendSegment(samples[s].Position, samples[last].Position, vertices, colors, stats, color);
                segments++;
            }
        }

        if (vertices.Count == 0) {
            return;
        }

        switch (kind) {
            case LaneKind.Road when forbidden:
                stats.RoadForbiddenSegments += segments;
                break;
            case LaneKind.Road:
                stats.RoadEnabledSegments += segments;
                break;
            case LaneKind.Connector when forbidden:
                stats.ConnectorForbiddenSegments += segments;
                break;
            default:
                stats.ConnectorEnabledSegments += segments;
                break;
        }

        tool.Begin(Mesh.PrimitiveType.Lines);
        tool.SetMaterial(MakeMaterial(color));
        for (int i = 0; i < vertices.Count; i++) {
            tool.SetColor(colors[i]);
            tool.AddVertex(vertices[i]);
        }

        tool.Commit(mesh);
        stats.Segments += segments;
        stats.VertexCount += vertices.Count;
    }

    static void EmitPorts(
        TrafficLaneGraph graph,
        ArrayMesh mesh,
        SurfaceTool tool,
        List<Vector3> vertices,
        List<Color> colors,
        IReadOnlySet<int>? focusOrigins,
        Stats stats) {
        vertices.Clear();
        colors.Clear();
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        ReadOnlySpan<LaneSample> allSamples = graph.Samples;
        for (int i = 0; i < lanes.Length; i++) {
            Lane lane = lanes[i];
            if (lane.Kind != LaneKind.Connector || lane.SampleCount < 2) {
                continue;
            }

            if (focusOrigins != null && !focusOrigins.Contains(lane.SourceOrigin)) {
                continue;
            }

            ReadOnlySpan<LaneSample> samples = allSamples.Slice(lane.FirstSample, lane.SampleCount);
            AppendTick(samples[0].Position, vertices, colors, stats);
            AppendTick(samples[samples.Length - 1].Position, vertices, colors, stats);
            stats.PortMarkers += 2;
        }

        if (vertices.Count == 0) {
            return;
        }

        tool.Begin(Mesh.PrimitiveType.Lines);
        tool.SetMaterial(MakeMaterial(PortColor));
        for (int i = 0; i < vertices.Count; i++) {
            tool.SetColor(colors[i]);
            tool.AddVertex(vertices[i]);
        }

        tool.Commit(mesh);
        stats.VertexCount += vertices.Count;
    }

    static void AppendSegment(
        Vec3 a,
        Vec3 b,
        List<Vector3> vertices,
        List<Color> colors,
        Stats stats,
        Color color) {
        Vector3 ga = FsVec.ToGodot(a);
        Vector3 gb = FsVec.ToGodot(b);
        vertices.Add(ga);
        vertices.Add(gb);
        colors.Add(color);
        colors.Add(color);
        Track(stats, ga);
        Track(stats, gb);
    }

    static void AppendTick(Vec3 position, List<Vector3> vertices, List<Color> colors, Stats stats) {
        Vector3 basePoint = FsVec.ToGodot(position);
        vertices.Add(basePoint);
        vertices.Add(basePoint + new Vector3(0f, 2.5f, 0f));
        colors.Add(PortColor);
        colors.Add(PortColor);
        Track(stats, basePoint);
    }

    static void Track(Stats stats, Vector3 v) {
        stats.Min = new Vector3(
            MathF.Min(stats.Min.X, v.X),
            MathF.Min(stats.Min.Y, v.Y),
            MathF.Min(stats.Min.Z, v.Z));
        stats.Max = new Vector3(
            MathF.Max(stats.Max.X, v.X),
            MathF.Max(stats.Max.Y, v.Y),
            MathF.Max(stats.Max.Z, v.Z));
    }

    static StandardMaterial3D MakeMaterial(Color color) {
        return new StandardMaterial3D {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = color,
            VertexColorUseAsAlbedo = true,
        };
    }
}
