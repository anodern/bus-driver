using System;

namespace BusDriver.Core.Editor;

/// <summary>
/// City origin 的属性快照（City Properties，只读）。<see cref="CityName"/> 是原版 Token
/// 的 ulong 直传值（字符串表引用，编辑器只透传不改写）。
/// </summary>
public sealed class CitySnapshot {
    public uint OriginIndex { get; }
    public int NodeIndex { get; }
    public ulong CityName { get; }
    public float Width { get; }
    public float Height { get; }

    public CitySnapshot(uint originIndex, int nodeIndex, ulong cityName, float width, float height) {
        OriginIndex = originIndex;
        NodeIndex = nodeIndex;
        CityName = cityName;
        Width = width;
        Height = height;
    }
}

/// <summary>City origin 的可编辑字段（City Properties）。nodeIndex 属结构字段，不在此编辑范围内。</summary>
public sealed class CityEdit {
    public ulong CityName { get; init; }
    public float Width { get; init; }
    public float Height { get; init; }

    public static CityEdit FromSnapshot(CitySnapshot snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new CityEdit {
            CityName = snapshot.CityName,
            Width = snapshot.Width,
            Height = snapshot.Height,
        };
    }
}
