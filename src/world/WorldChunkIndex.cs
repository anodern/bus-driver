using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class WorldChunkIndex {
    public int ChunkSize { get; init; } = 256;

    readonly Dictionary<(int cx, int cz), List<uint>> _origins = new();

    public IReadOnlyDictionary<(int cx, int cz), List<uint>> Chunks => _origins;

    public void Build(MbdFile mbd) {
        _origins.Clear();
        for (uint i = 0; i < mbd.originCount; i++) {
            var origin = mbd.origins[i];
            if (origin == null) {
                continue;
            }

            var center = GetOriginCenter(mbd, origin, i);
            var chunk = WorldToChunk(center);
            if (!_origins.TryGetValue(chunk, out var list)) {
                list = [];
                _origins[chunk] = list;
            }
            list.Add(i);
        }
    }

    public Vector3 GetOriginCenter(MbdFile mbd, Origin origin, uint originIndex) {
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
            case MbdFile.Mover mover when mover.nodeCount > 0 && mover.nodeIndexs[0] < mbd.nodes.Length:
                return FsVec.ToGodot(mbd.nodes[mover.nodeIndexs[0]].position);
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
