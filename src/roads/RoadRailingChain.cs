using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>Connected road origins that share the same side railing type.</summary>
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
        var visitedBackward = new HashSet<uint> { originIndex };
        while (true) {
            var previous = FindPrevious(mbd, head, headRoad, isLeft);
            if (previous == null || !visitedBackward.Add(previous.Value)) {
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
        var visitedForward = new HashSet<uint> { head };
        while (true) {
            var next = FindNext(mbd, tail, tailRoad, isLeft);
            if (next == null || !visitedForward.Add(next.Value)) {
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

    static bool CanChain(MbdFile mbd, MbdFile.Road left, MbdFile.Road right, bool isLeft) {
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

        if (!NodesConnect(mbd, left.endIndex, right.startIndex)) {
            return false;
        }

        return true;
    }

    static bool NodesConnect(MbdFile mbd, uint leftEndNode, uint rightStartNode) {
        if (leftEndNode == rightStartNode) {
            return true;
        }

        if (leftEndNode >= mbd.nodes.Length || rightStartNode >= mbd.nodes.Length) {
            return false;
        }

        var leftPos = FsVec.ToGodot(mbd.nodes[leftEndNode].position);
        var rightPos = FsVec.ToGodot(mbd.nodes[rightStartNode].position);
        return leftPos.DistanceTo(rightPos) < 0.1f;
    }

    static uint? FindPrevious(MbdFile mbd, uint originIndex, MbdFile.Road road, bool isLeft) {
        if (road.startIndex >= mbd.nodes.Length) {
            return null;
        }

        uint candidate = mbd.nodes[road.startIndex].backOrigin;
        if (candidate == originIndex) {
            return null;
        }

        var other = GetRoad(mbd, candidate);
        if (other == null || !CanChain(mbd, other, road, isLeft)) {
            return null;
        }

        return candidate;
    }

    static uint? FindNext(MbdFile mbd, uint originIndex, MbdFile.Road road, bool isLeft) {
        if (road.endIndex >= mbd.nodes.Length) {
            return null;
        }

        uint candidate = mbd.nodes[road.endIndex].thisOrigin;
        if (candidate == originIndex) {
            return null;
        }

        var other = GetRoad(mbd, candidate);
        if (other == null || !CanChain(mbd, road, other, isLeft)) {
            return null;
        }

        return candidate;
    }
}
