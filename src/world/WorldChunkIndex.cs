using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class WorldChunkIndex {
    public int ChunkSize { get; init; } = 256;

    readonly Dictionary<(int cx, int cz), List<uint>> _origins = new();

    /// <summary>
    /// Origins that belong to more than one chunk: a Mover whose route crosses chunk borders. They are
    /// registered in <b>every</b> chunk the route runs through, so the whole mover loads as soon as any part
    /// of its route is nearby (a 5 km airliner route otherwise existed only at its first node). The world
    /// loader reference-counts these so exactly one instance is alive while any host chunk is loaded.
    /// </summary>
    readonly HashSet<uint> _multiChunkOrigins = [];

    public IReadOnlyDictionary<(int cx, int cz), List<uint>> Chunks => _origins;

    public IReadOnlySet<uint> MultiChunkOrigins => _multiChunkOrigins;

    public void Build(MbdFile mbd) {
        _origins.Clear();
        _multiChunkOrigins.Clear();
        for (uint i = 0; i < mbd.originCount; i++) {
            var origin = mbd.origins[i];
            if (origin == null) {
                continue;
            }

            if (origin is MbdFile.Mover mover) {
                HashSet<(int cx, int cz)> routeChunks = MoverRouteChunks(mbd, mover);
                if (routeChunks.Count == 0) {
                    routeChunks.Add(WorldToChunk(GetOriginCenter(mbd, origin, i)));
                }

                foreach (var chunk in routeChunks) {
                    Track(chunk, i);
                }

                if (routeChunks.Count > 1) {
                    _multiChunkOrigins.Add(i);
                }

                continue;
            }

            var center = GetOriginCenter(mbd, origin, i);
            Track(WorldToChunk(center), i);
        }
    }

    void Track((int cx, int cz) chunk, uint originIndex) {
        if (!_origins.TryGetValue(chunk, out var list)) {
            list = [];
            _origins[chunk] = list;
        }

        list.Add(originIndex);
    }

    /// <summary>
    /// Every chunk a Mover's route passes through, sampled along the actual motion path (so a curved route
    /// is covered, not just its chords) at a quarter of a chunk per step.
    /// </summary>
    HashSet<(int cx, int cz)> MoverRouteChunks(MbdFile mbd, MbdFile.Mover mover) {
        var chunks = new HashSet<(int cx, int cz)>();
        var points = new List<Vector3>();
        foreach (uint index in mover.nodeIndexs) {
            if (index < mbd.nodes.Length) {
                points.Add(FsVec.ToGodot(mbd.nodes[index].position));
            }
        }

        if (points.Count == 0) {
            return chunks;
        }

        var nodes = new List<Vec3>(points.Count);
        foreach (Vector3 point in points) {
            nodes.Add(new Vec3(point.X, point.Y, point.Z));
        }

        var path = MoverPath.FromMoverRecord(
            mover.moverNum,
            nodes.ToArray(),
            mover.tangents,
            mover.speed,
            mover.delay,
            (mover.flag & (uint)MbdFile.Mover.Flag.UseCurve) != 0,
            (mover.flag & (uint)MbdFile.Mover.Flag.BounceAtEnd) != 0);

        if (path.PathLength <= 0f) {
            foreach (Vector3 point in points) {
                chunks.Add(WorldToChunk(point));
            }

            return chunks;
        }

        float step = MathF.Max(ChunkSize * 0.25f, 1f);
        for (float distance = 0f; distance < path.PathLength; distance += step) {
            chunks.Add(WorldToChunk(FsVec.ToGodot(path.Sample(distance))));
        }

        chunks.Add(WorldToChunk(FsVec.ToGodot(path.Sample(path.PathLength))));
        return chunks;
    }

    public Vector3 GetOriginCenter(MbdFile mbd, Origin origin, uint originIndex) {
        // A Mover is dynamic and its dataHead bounds span the whole route — kilometres for an aircraft — so
        // the bounding-box midpoint rule below would host it near the middle of its path and it would never
        // load where it actually appears. Host movers at their travel start node instead.
        if (origin is MbdFile.Mover mover) {
            return MoverStart(mbd, mover);
        }

        var b1 = origin.dataHead.bound1;
        var b2 = origin.dataHead.bound2;
        if (MathF.Abs(b1.x - b2.x) > 0.01f || MathF.Abs(b1.y - b2.y) > 0.01f || MathF.Abs(b1.z - b2.z) > 0.01f) {
            return FsVec.ToGodot(new Vec3(
                (b1.x + b2.x) * 0.5f,
                (b1.y + b2.y) * 0.5f,
                (b1.z + b2.z) * 0.5f));
        }

        return GetFallbackCenter(mbd, origin, originIndex);
    }

    /// <summary>
    /// Where a Mover actually appears: the FIRST stored node, which is where a moving mover starts and where
    /// a parked one stands. Hosting by that node keeps it loaded where the player sees it; the
    /// bounding-box midpoint rule would host a 2 km aircraft route in the middle of nowhere.
    /// </summary>
    static Vector3 MoverStart(MbdFile mbd, MbdFile.Mover mover) {
        uint[] nodes = mover.nodeIndexs;
        if (nodes.Length == 0) {
            return Vector3.Zero;
        }

        uint index = nodes[0];
        return index < mbd.nodes.Length ? FsVec.ToGodot(mbd.nodes[index].position) : Vector3.Zero;
    }

    static Vector3 GetFallbackCenter(MbdFile mbd, Origin origin, uint originIndex) {
        switch (origin) {
            case MbdFile.Model model when model.nodeIndex < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[model.nodeIndex].position);
            case MbdFile.MissionModel mission when mission.nodeIndex < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[mission.nodeIndex].position);
            case MbdFile.AnimatedModel animated when animated.nodeIndex < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[animated.nodeIndex].position);
            case MbdFile.BusStop stop when stop.nodeIndex < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[stop.nodeIndex].position);
            case MbdFile.City city when city.nodeIndex < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[city.nodeIndex].position);
            case MbdFile.NoWeather nw when nw.nodeIndex < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[nw.nodeIndex].position);
            case MbdFile.Road road when road.startIndex < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[road.startIndex].position);
            case MbdFile.Prefab prefab when prefab.indexs.Length > 0 && prefab.indexs[0] < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[prefab.indexs[0]].position);
            case MbdFile.Building building when building.index0 < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[building.index0].position);
            // (Movers are handled in GetOriginCenter before the bounding-box rule, not here.)
            case MbdFile.QuestPoint quest when quest.nodeCount > 0 && quest.nodeIndexs[0] < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[quest.nodeIndexs[0]].position);
            case MbdFile.CutPlane cut when cut.index1 < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[cut.index1].position);
            default:
                return Vector3.Zero;
        }
    }

    public (int cx, int cz) WorldToChunk(Vector3 worldPos) {
        int cx = Mathf.FloorToInt(worldPos.X / ChunkSize);
        int cz = Mathf.FloorToInt(worldPos.Z / ChunkSize);
        return (cx, cz);
    }

    public Vector3 ChunkCenter((int cx, int cz) chunk) {
        return new Vector3(
            (chunk.cx + 0.5f) * ChunkSize,
            0f,
            (chunk.cz + 0.5f) * ChunkSize);
    }

    public float ChunkDistance((int cx, int cz) chunk, Vector3 cameraPos) {
        var center = ChunkCenter(chunk);
        var dx = center.X - cameraPos.X;
        var dz = center.Z - cameraPos.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}
