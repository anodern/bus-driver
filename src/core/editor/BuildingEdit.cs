using System;

namespace BusDriver.Core.Editor;

/// <summary>Building 的一个模型条目（Building Properties 的 Models 组，只读快照）。</summary>
public readonly struct BuildingModelSnapshot {
    public byte ModelNum { get; }
    public byte BaseLook { get; }
    public byte TopLook { get; }
    public byte AccLook { get; }

    public BuildingModelSnapshot(byte modelNum, byte baseLook, byte topLook, byte accLook) {
        ModelNum = modelNum;
        BaseLook = baseLook;
        TopLook = topLook;
        AccLook = accLook;
    }
}

/// <summary>Building 的一个 add 条目（Building Properties 的 Adds 组，只读快照）。</summary>
public readonly struct BuildingAddSnapshot {
    public byte BaseModel { get; }
    public byte TopModel { get; }
    public byte AccModel { get; }
    public byte Unbyte { get; }

    public BuildingAddSnapshot(byte baseModel, byte topModel, byte accModel, byte unbyte) {
        BaseModel = baseModel;
        TopModel = topModel;
        AccModel = accModel;
        Unbyte = unbyte;
    }
}

/// <summary>
/// Building origin 的属性快照（Building Properties，只读）。
/// <see cref="Index0"/>..<see cref="Index3"/> 是节点引用（结构字段，不在编辑范围内）；
/// <see cref="FirstBuilding"/>/<see cref="FbLook"/> = 0xFFFFFFFF 表示「无」。
/// </summary>
public sealed class BuildingSnapshot {
    public uint OriginIndex { get; }
    public int NodeIndex { get; }
    public uint BuildingNum { get; }
    public uint Index0 { get; }
    public uint Index1 { get; }
    public uint Index2 { get; }
    public uint Index3 { get; }
    public float Length { get; }
    public uint FirstBuilding { get; }
    public uint FbLook { get; }
    public uint Seed { get; }
    public float Float1 { get; }
    public uint Flag { get; }
    public byte Distance { get; }
    public BuildingModelSnapshot[] Models { get; }
    public BuildingAddSnapshot[] Adds { get; }

    public BuildingSnapshot(
        uint originIndex,
        int nodeIndex,
        uint buildingNum,
        uint index0,
        uint index1,
        uint index2,
        uint index3,
        float length,
        uint firstBuilding,
        uint fbLook,
        uint seed,
        float float1,
        uint flag,
        byte distance,
        BuildingModelSnapshot[] models,
        BuildingAddSnapshot[] adds) {
        OriginIndex = originIndex;
        NodeIndex = nodeIndex;
        BuildingNum = buildingNum;
        Index0 = index0;
        Index1 = index1;
        Index2 = index2;
        Index3 = index3;
        Length = length;
        FirstBuilding = firstBuilding;
        FbLook = fbLook;
        Seed = seed;
        Float1 = float1;
        Flag = flag;
        Distance = distance;
        Models = models;
        Adds = adds;
    }
}

/// <summary>
/// Building origin 的可编辑字段（Building Properties）。写下时 <c>modelCount</c>/<c>addCount</c>
/// 按数组长度同步；<see cref="FirstBuilding"/>/<see cref="FbLook"/>=0xFFFFFFFF 表示「无」。
/// index0..3/length 属结构字段，不在本编辑范围内。
/// </summary>
public sealed record BuildingEdit {
    public uint BuildingNum { get; init; }
    public uint FirstBuilding { get; init; }
    public uint FbLook { get; init; }
    public uint Seed { get; init; }
    public float Float1 { get; init; }
    public uint Flag { get; init; }
    public byte Distance { get; init; }
    public BuildingModelSnapshot[] Models { get; init; } = Array.Empty<BuildingModelSnapshot>();
    public BuildingAddSnapshot[] Adds { get; init; } = Array.Empty<BuildingAddSnapshot>();

    public static BuildingEdit FromSnapshot(BuildingSnapshot snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new BuildingEdit {
            BuildingNum = snapshot.BuildingNum,
            FirstBuilding = snapshot.FirstBuilding,
            FbLook = snapshot.FbLook,
            Seed = snapshot.Seed,
            Float1 = snapshot.Float1,
            Flag = snapshot.Flag,
            Distance = snapshot.Distance,
            Models = (BuildingModelSnapshot[])snapshot.Models.Clone(),
            Adds = (BuildingAddSnapshot[])snapshot.Adds.Clone(),
        };
    }
}
