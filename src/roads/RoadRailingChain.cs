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

        return HasRoadSurface(left) && HasRoadSurface(right);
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

    static bool HasRoadSurface(MbdFile.Road road) =>
        !GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain);

    static uint? FindPrevious(MbdFile mbd, uint originIndex, MbdFile.Road road, bool isLeft) {
        uint? best = null;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (i == originIndex) {
                continue;
            }

            if (GetRoad(mbd, i) is not MbdFile.Road other) {
                continue;
            }

            if (!CanChain(mbd, other, road, isLeft)) {
                continue;
            }

            if (i == originIndex - 1) {
                return i;
            }

            if (best == null || i > best) {
                best = i;
            }
        }

        return best;
    }

    static uint? FindNext(MbdFile mbd, uint originIndex, MbdFile.Road road, bool isLeft) {
        uint? best = null;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (i == originIndex) {
                continue;
            }

            if (GetRoad(mbd, i) is not MbdFile.Road other) {
                continue;
            }

            if (!CanChain(mbd, road, other, isLeft)) {
                continue;
            }

            if (i == originIndex + 1) {
                return i;
            }

            if (best == null || i < best) {
                best = i;
            }
        }

        return best;
    }
}
