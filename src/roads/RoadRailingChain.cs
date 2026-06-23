using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver;

/// <summary>Consecutive road origins that share the same side railing type.</summary>
public readonly struct RoadRailingSpan {
    public uint TotalSegments { get; init; }
    public uint SegmentStartIndex { get; init; }
}

public static class RoadRailingChain {
    public static RoadRailingSpan ResolveSpan(MbdFile mbd, uint originIndex, MbdFile.Road road, bool isLeft) {
        var chain = ResolveChain(mbd, originIndex, road, isLeft);
        uint total = 0;
        uint segmentStart = 0;
        foreach (var (index, chainRoad) in chain) {
            if (index == originIndex) {
                segmentStart = total;
            }
            total += ComputeSegmentNum(chainRoad);
        }

        return new RoadRailingSpan {
            TotalSegments = total,
            SegmentStartIndex = segmentStart,
        };
    }

    public static uint ComputeSegmentNum(MbdFile.Road road) {
        return GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.HalfRoadStep)
            ? (uint)Math.Max((int)(road.tangent / 5f), 1)
            : (uint)Math.Max((int)(road.tangent / 15f), 1);
    }

    public static List<(uint OriginIndex, MbdFile.Road Road)> ResolveChain(
        MbdFile mbd,
        uint originIndex,
        MbdFile.Road road,
        bool isLeft) {
        uint head = originIndex;
        var headRoad = road;
        while (true) {
            var previous = FindPrevious(mbd, head, headRoad, isLeft);
            if (previous == null) {
                break;
            }

            head = previous.Value;
            headRoad = GetRoad(mbd, head)!;
        }

        var chain = new List<(uint OriginIndex, MbdFile.Road Road)> {
            (head, headRoad),
        };

        uint tail = head;
        var tailRoad = headRoad;
        while (true) {
            var next = FindNext(mbd, tail, tailRoad, isLeft);
            if (next == null) {
                break;
            }

            tail = next.Value;
            tailRoad = GetRoad(mbd, tail)!;
            chain.Add((tail, tailRoad));
        }

        return chain;
    }

    static MbdFile.Road? GetRoad(MbdFile mbd, uint originIndex) {
        if (originIndex >= mbd.originCount) {
            return null;
        }

        return mbd.origins[originIndex] as MbdFile.Road;
    }

    static bool CanChain(MbdFile.Road left, MbdFile.Road right, bool isLeft) {
        var leftData = isLeft ? left.dataLeft : left.dataRight;
        var rightData = isLeft ? right.dataLeft : right.dataRight;
        if (leftData.railNum == 0xFFFF || rightData.railNum == 0xFFFF) {
            return false;
        }

        if (leftData.railNum != rightData.railNum) {
            return false;
        }

        if (leftData.railOffset != rightData.railOffset) {
            return false;
        }

        if (left.endIndex != right.startIndex) {
            return false;
        }

        uint invertFlag = isLeft
            ? (uint)MbdFile.Road.Flag.LeftInvertRailing
            : (uint)MbdFile.Road.Flag.RightInvertRailing;
        return GameFlags.GetFlag(left.flag, invertFlag) == GameFlags.GetFlag(right.flag, invertFlag);
    }

    static uint? FindPrevious(MbdFile mbd, uint originIndex, MbdFile.Road road, bool isLeft) {
        if (originIndex == 0) {
            return null;
        }

        uint candidate = originIndex - 1;
        if (GetRoad(mbd, candidate) is not MbdFile.Road other) {
            return null;
        }

        return CanChain(other, road, isLeft) ? candidate : null;
    }

    static uint? FindNext(MbdFile mbd, uint originIndex, MbdFile.Road road, bool isLeft) {
        uint candidate = originIndex + 1;
        if (candidate >= mbd.originCount) {
            return null;
        }

        if (GetRoad(mbd, candidate) is not MbdFile.Road other) {
            return null;
        }

        return CanChain(road, other, isLeft) ? candidate : null;
    }
}
