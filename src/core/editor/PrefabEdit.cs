using System;
using System.Collections.Generic;

namespace BusDriver.Core.Editor;

/// <summary>
/// Prefab 单个节点对应的地形剖面快照（对应 <c>MbdFile.PrefabTerrain</c>，长度 = PDD 节点数）。
/// <see cref="TerrType"/> 在原版线格式中按 1 B 读写，因此以 byte 暴露。
/// </summary>
public readonly struct PrefabTerrainSnapshot {
    public byte TerrQuad { get; init; }
    public byte TerrType { get; init; }
    public ushort Reserved { get; init; }
    public ushort TerrMatNum { get; init; }
    public float TerCoef { get; init; }
    public ushort Tree { get; init; }
}

/// <summary>
/// Prefab origin 的属性快照（Prefab Edge Properties）。<see cref="NodeIndexes"/> 对应 <c>Prefab.indexs</c>
/// （MBD 节点索引），<see cref="Terrain"/> 对应 <c>Prefab.terrain</c>；两者长度都等于
/// <c>Cache.GetPdd(PrefabNum).nodeCount</c>。
/// <para><see cref="NodeIndex"/> 是 PDD 内部节点号（不是 MBD 节点索引），按原值直传。</para>
/// </summary>
public sealed class PrefabSnapshot {
    public uint OriginIndex { get; init; }
    public int PrefabNum { get; init; }
    public int LookNum { get; init; }
    public short Unknown { get; init; }
    public short NodeIndex { get; init; }
    public short RotY { get; init; }
    public short RotZ { get; init; }
    public uint Flag { get; init; }

    /// <summary>Distance type（<c>Origin.distance</c>，0/1/2/3 = Default/Near/Medium/Far）。</summary>
    public byte Distance { get; init; }

    public IReadOnlyList<uint> NodeIndexes { get; init; } = Array.Empty<uint>();
    public IReadOnlyList<PrefabTerrainSnapshot> Terrain { get; init; } = Array.Empty<PrefabTerrainSnapshot>();
}

/// <summary>
/// Prefab 属性编辑输入（Prefab Edge Properties 可写字段）。<see cref="NodeIndexes"/> 与
/// <see cref="Terrain"/> 必须等长且长度符合 <c>prefabNum</c> 对应 PDD 的节点数，否则 Apply 拒绝。
/// </summary>
public sealed class PrefabEdit {
    public int PrefabNum { get; init; }
    public int LookNum { get; init; }
    public short Unknown { get; init; }
    public short NodeIndex { get; init; }
    public short RotY { get; init; }
    public short RotZ { get; init; }
    public uint Flag { get; init; }

    /// <summary>Distance type（<c>Origin.distance</c>，0/1/2/3 = Default/Near/Medium/Far）。</summary>
    public byte Distance { get; init; }

    public IReadOnlyList<uint> NodeIndexes { get; init; } = Array.Empty<uint>();
    public IReadOnlyList<PrefabTerrainSnapshot> Terrain { get; init; } = Array.Empty<PrefabTerrainSnapshot>();
}
