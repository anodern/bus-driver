using System;

namespace BusDriver.Core.Editor;

/// <summary>
/// Mover origin 的属性快照（Mover Properties，只读）。
/// <see cref="Flag"/> 是 <c>Mover.Flag</c> 字节（UseCurve/ActiveDay/ActiveNight/BounceAtEnd/FollowDir）；
/// <see cref="TangentCount"/>/<see cref="NodeCount"/> 为当前记录数组长度（正常文件与记录计数一致）。
/// <see cref="NodeIndex"/> = 航线首节点（= NodeIndexes[0]，只读锚点）。
/// </summary>
public sealed class MoverSnapshot {
    public uint OriginIndex { get; }
    public int NodeIndex { get; }
    public ushort MoverNum { get; }
    public float Speed { get; }
    public float Delay { get; }
    public byte Flag { get; }
    public byte Distance { get; }
    public int TangentCount { get; }
    public float[] Tangents { get; }
    public int NodeCount { get; }
    public uint[] NodeIndexes { get; }

    public MoverSnapshot(
        uint originIndex,
        int nodeIndex,
        ushort moverNum,
        float speed,
        float delay,
        byte flag,
        byte distance,
        int tangentCount,
        float[] tangents,
        int nodeCount,
        uint[] nodeIndexes) {
        OriginIndex = originIndex;
        NodeIndex = nodeIndex;
        MoverNum = moverNum;
        Speed = speed;
        Delay = delay;
        Flag = flag;
        Distance = distance;
        TangentCount = tangentCount;
        Tangents = tangents;
        NodeCount = nodeCount;
        NodeIndexes = nodeIndexes;
    }
}

/// <summary>
/// Mover origin 的可编辑字段（Mover Properties）。写下时 <c>tangentCount</c>/<c>nodeCount</c>
/// 按数组长度同步；<c>nodeIndexs</c> 至少 2 个且均须指向存在的节点。
/// </summary>
public sealed record MoverEdit {
    public ushort MoverNum { get; init; }
    public float Speed { get; init; }
    public float Delay { get; init; }
    public byte Flag { get; init; }
    public byte Distance { get; init; }
    public float[] Tangents { get; init; } = Array.Empty<float>();
    public uint[] NodeIndexes { get; init; } = Array.Empty<uint>();

    public static MoverEdit FromSnapshot(MoverSnapshot snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new MoverEdit {
            MoverNum = snapshot.MoverNum,
            Speed = snapshot.Speed,
            Delay = snapshot.Delay,
            Flag = snapshot.Flag,
            Distance = snapshot.Distance,
            Tangents = (float[])snapshot.Tangents.Clone(),
            NodeIndexes = (uint[])snapshot.NodeIndexes.Clone(),
        };
    }
}
