using System;
using System.Collections.Generic;
using BusDriver.Core;

namespace BusDriver.Core.Editor;

/// <summary>
/// Road 单侧属性快照（对应 MBD <c>RoadData</c>：<c>Road.dataLeft</c> / <c>Road.dataRight</c>）。
/// 引擎无关，供 Road Edge Properties 窗口展示。
/// </summary>
public readonly struct RoadSideSnapshot {
    public ushort RailNum { get; init; }
    public short RailOffset { get; init; }
    public ushort ModelNum { get; init; }
    public short ModelOffset { get; init; }
    public ushort ModelDistance { get; init; }
    public ushort TerrMatNum { get; init; }
    public ushort TerrQuad { get; init; }
    public ushort TerrType { get; init; }
    public float TerrCoef { get; init; }
    public ushort Tree { get; init; }
    public ushort Sidewalk { get; init; }
    public uint Height { get; init; }
}

/// <summary>Road 单侧属性的可编辑输入（字段同 <see cref="RoadSideSnapshot"/>）。</summary>
public struct RoadSideEdit {
    public ushort RailNum { get; init; }
    public short RailOffset { get; init; }
    public ushort ModelNum { get; init; }
    public short ModelOffset { get; init; }
    public ushort ModelDistance { get; init; }
    public ushort TerrMatNum { get; init; }
    public ushort TerrQuad { get; init; }
    public ushort TerrType { get; init; }
    public float TerrCoef { get; init; }
    public ushort Tree { get; init; }
    public ushort Sidewalk { get; init; }
    public uint Height { get; init; }
}

/// <summary>
/// Road origin 的属性快照（Road Edge Properties）：Road 记录字段 + 左右 RoadData + 挂在该道路上的 sign 列表。
/// <para><see cref="NodeIndex"/> 取 <c>Road.startIndex</c>（道路起点节点）；<see cref="Tangent"/> 对应 MBD 原生单
/// float，仅 x 分量有效（y/z = 0）；<see cref="Unknown"/> 是原生 uint 的低 16 位（只读展示，Apply 不改）。</para>
/// </summary>
public sealed class RoadSnapshot {
    public uint OriginIndex { get; init; }
    public uint NodeIndex { get; init; }
    public int RoadNum { get; init; }
    public int MatNum { get; init; }
    public ushort CenterNum { get; init; }
    public uint Flag { get; init; }
    public byte Distance { get; init; }
    public uint StartIndex { get; init; }
    public uint EndIndex { get; init; }
    public Vec3 Tangent { get; init; }
    public ushort Unknown { get; init; }
    public RoadSideSnapshot Left { get; init; }
    public RoadSideSnapshot Right { get; init; }
    public IReadOnlyList<SignSnapshot> Signs { get; init; } = Array.Empty<SignSnapshot>();
}

/// <summary>
/// Road 属性编辑输入（Road Edge Properties 可写字段）。startIndex/endIndex/tangent/unknown 属结构/派生字段，
/// 不在本编辑器中修改；flag/distance 来自 <see cref="Origin"/>。
/// </summary>
public sealed class RoadEdit {
    public int RoadNum { get; init; }
    public int MatNum { get; init; }
    public ushort CenterNum { get; init; }
    public uint Flag { get; init; }
    public byte Distance { get; init; }
    public RoadSideEdit Left { get; init; }
    public RoadSideEdit Right { get; init; }
}
