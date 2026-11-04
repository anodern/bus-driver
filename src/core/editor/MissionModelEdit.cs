using System;
using BusDriver.Core;

namespace BusDriver.Core.Editor;

/// <summary>
/// MissionModel origin 的属性快照（Mission Model Properties，只读）。
/// <see cref="MissionNames"/> 是原版 Token ulong 直传值列表；写下时 <c>missionCount</c>
/// 按列表长度同步（原版记录要求二者一致）。
/// </summary>
public sealed class MissionModelSnapshot {
    public uint OriginIndex { get; }
    public int NodeIndex { get; }
    public uint ModelNum { get; }
    public uint MatNum { get; }
    public Vec3 Rotation { get; }
    public Vec3 Scale { get; }
    public byte Distance { get; }
    public ulong[] MissionNames { get; }

    public MissionModelSnapshot(
        uint originIndex,
        int nodeIndex,
        uint modelNum,
        uint matNum,
        Vec3 rotation,
        Vec3 scale,
        byte distance,
        ulong[] missionNames) {
        OriginIndex = originIndex;
        NodeIndex = nodeIndex;
        ModelNum = modelNum;
        MatNum = matNum;
        Rotation = rotation;
        Scale = scale;
        Distance = distance;
        MissionNames = missionNames;
    }
}

/// <summary>MissionModel origin 的可编辑字段（Mission Model Properties）。nodeIndex 属结构字段，不在此编辑范围内。</summary>
public sealed record MissionModelEdit {
    public uint ModelNum { get; init; }
    public uint MatNum { get; init; }
    public Vec3 Rotation { get; init; }
    public Vec3 Scale { get; init; } = Vec3.One;
    public byte Distance { get; init; }
    public ulong[] MissionNames { get; init; } = Array.Empty<ulong>();

    public static MissionModelEdit FromSnapshot(MissionModelSnapshot snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new MissionModelEdit {
            ModelNum = snapshot.ModelNum,
            MatNum = snapshot.MatNum,
            Rotation = snapshot.Rotation,
            Scale = snapshot.Scale,
            Distance = snapshot.Distance,
            MissionNames = (ulong[])snapshot.MissionNames.Clone(),
        };
    }
}
