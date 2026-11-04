using System;

namespace BusDriver.Core.Editor;

/// <summary>
/// BusStop origin 的属性快照（BusStop Properties 对话框，只读）。
/// <see cref="NodeIndex"/> 是 origin 引用的 MBD 节点索引（只读，不在本编辑范围内）。
/// </summary>
public sealed class BusStopSnapshot {
    public uint OriginIndex { get; }
    public int NodeIndex { get; }
    public ushort StopNum { get; }
    public uint StopId { get; }

    public BusStopSnapshot(uint originIndex, int nodeIndex, ushort stopNum, uint stopId) {
        OriginIndex = originIndex;
        NodeIndex = nodeIndex;
        StopNum = stopNum;
        StopId = stopId;
    }
}

/// <summary>
/// BusStop origin 的可编辑字段（BusStop Properties）。nodeIndex 属结构字段，不在此编辑范围内。
/// </summary>
public sealed class BusStopEdit {
    public ushort StopNum { get; init; }
    public uint StopId { get; init; }

    public static BusStopEdit FromSnapshot(BusStopSnapshot snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new BusStopEdit {
            StopNum = snapshot.StopNum,
            StopId = snapshot.StopId,
        };
    }
}
