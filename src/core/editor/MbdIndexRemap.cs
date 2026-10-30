using System;
using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver.Core.Editor;

/// <summary>
/// MBD 索引重映射的唯一入口。MBD 里存在两套**互不相干**的数组索引：
/// <list type="bullet">
/// <item>origin 索引 = <see cref="MbdFile.origins"/> 下标；引用字段是 <see cref="MbdNode.thisOrigin"/> /
/// <see cref="MbdNode.backOrigin"/>（<c>0xFFFFFFFF</c> = 无）。</item>
/// <item>node 索引 = <see cref="MbdFile.nodes"/> 下标；引用字段见 <see cref="EnumerateNodeReferences"/>。</item>
/// </list>
/// 规则（2026-10-29 按 MbdFile.cs 实际字段与 base 数据核验）：
/// <list type="bullet">
/// <item><b>不要</b>重映射 <c>Prefab.nodeIndex</c>：它是 <b>PDD 内节点号</b>（short，相对 prefab PDD），
/// 不是 MBD node 索引；重映射会破坏 prefab 地形/节点对齐。</item>
/// <item><b>不要</b>重映射 <c>Building.firstBuilding</c>：它是模型编号（byte 范围，非 origin 索引）；
/// <c>Building.fbLook</c> 是 look 编号。</item>
/// <item><c>SignData.SignSubData.road</c> 是 8 B base-38 token（路名牌内容），不是 origin 索引。</item>
/// </list>
/// 增删/重排必须在同一事务里先建映射表、再统一 remap、最后重建句柄表（见 <see cref="MbdDocument"/>）。
/// </summary>
public static class MbdIndexRemap {
    /// <summary>"无引用"哨兵值（MBD 用 <c>0xFFFFFFFF</c>）。</summary>
    public const uint None = uint.MaxValue;

    // ------------------------------------------------------------------
    // origin 索引 → 引用（MbdNode.thisOrigin / backOrigin）
    // ------------------------------------------------------------------

    /// <summary>
    /// 重映射节点里的 origin 索引字段。调用方负责先重排 <see cref="MbdFile.origins"/> 数组；
    /// <paramref name="originMap"/> 把旧 origin 下标映射为新下标，映射为 <see cref="None"/> 表示"无 origin"。
    /// <paramref name="newOriginCount"/> 非空时做越界校验（越界抛 <see cref="InvalidOperationException"/>）。
    /// </summary>
    public static void RemapOrigins(MbdFile mbd, Func<uint, uint> originMap, uint? newOriginCount = null) {
        ArgumentNullException.ThrowIfNull(mbd);
        ArgumentNullException.ThrowIfNull(originMap);
        for (int i = 0; i < mbd.nodes.Length; i++) {
            MbdNode node = mbd.nodes[i] ?? throw new InvalidOperationException($"nodes[{i}] 为 null");
            node.thisOrigin = MapOriginIndex(node.thisOrigin, originMap, newOriginCount, "thisOrigin", i);
            node.backOrigin = MapOriginIndex(node.backOrigin, originMap, newOriginCount, "backOrigin", i);
        }
    }

    static uint MapOriginIndex(uint value, Func<uint, uint> map, uint? newOriginCount, string field, int nodeIndex) {
        if (value == None) {
            return None;
        }
        uint mapped = map(value);
        if (newOriginCount is uint count && mapped != None && mapped >= count) {
            throw new InvalidOperationException(
                $"origin 重映射越界：node[{nodeIndex}].{field} 旧值 {value} → 新值 {mapped}（新 originCount={count}）");
        }
        return mapped;
    }

    // ------------------------------------------------------------------
    // node 索引 → 引用（origin 记录内的节点字段）
    // ------------------------------------------------------------------

    /// <summary>
    /// 重映射 origin 记录里的 node 索引字段。调用方负责先重排 <see cref="MbdFile.nodes"/> 数组；
    /// <paramref name="nodeMap"/> 把旧 node 下标映射为新下标。
    /// <paramref name="newNodeCount"/> 非空时做越界校验；<paramref name="allowDangling"/> 为 true 时
    /// 允许映射为 <see cref="None"/>（由校验器随后报错），默认抛异常拒绝静默损坏。
    /// </summary>
    public static void RemapNodes(MbdFile mbd, Func<uint, uint> nodeMap, uint? newNodeCount = null,
        bool allowDangling = false) {
        ArgumentNullException.ThrowIfNull(mbd);
        ArgumentNullException.ThrowIfNull(nodeMap);
        for (int i = 0; i < mbd.origins.Length; i++) {
            Origin origin = mbd.origins[i] ?? throw new InvalidOperationException($"origins[{i}] 为 null");
            foreach ((string field, uint value) in DescribeNodeReferences(origin)) {
                if (value == None) {
                    continue; // 保留既有哨兵（不臆造语义）
                }
                uint mapped = nodeMap(value);
                if (mapped == None) {
                    if (!allowDangling) {
                        throw new InvalidOperationException(
                            $"node 重映射把 origin[{i}] 的 {field} 指向被删除节点（旧值 {value}）");
                    }
                } else if (newNodeCount is uint count && mapped >= count) {
                    throw new InvalidOperationException(
                        $"node 重映射越界：origin[{i}].{field} 旧值 {value} → 新值 {mapped}（新 nodeCount={count}）");
                }
                WriteNodeReference(origin, field, mapped);
            }
        }
    }

    /// <summary>枚举 origin 记录中全部"指向 nodes[]"的字段（字段名 + 旧值，含哨兵）。</summary>
    public static IEnumerable<(string Field, uint Value)> EnumerateNodeReferences(Origin origin) {
        ArgumentNullException.ThrowIfNull(origin);
        foreach ((string field, uint value) in DescribeNodeReferences(origin)) {
            yield return (field, value);
        }
    }

    static IEnumerable<(string Field, uint Value)> DescribeNodeReferences(Origin origin) {
        switch (origin) {
            case MbdFile.Road road:
                yield return ("startIndex", road.startIndex);
                yield return ("endIndex", road.endIndex);
                break;
            case MbdFile.Prefab prefab:
                if (prefab.indexs != null) {
                    for (int i = 0; i < prefab.indexs.Length; i++) {
                        yield return ($"indexs[{i}]", prefab.indexs[i]);
                    }
                }
                // prefab.nodeIndex 是 PDD 内节点号，不是 MBD node 索引：故意不列入。
                break;
            case MbdFile.Building building:
                yield return ("index0", building.index0);
                yield return ("index1", building.index1);
                yield return ("index2", building.index2);
                yield return ("index3", building.index3);
                break;
            case MbdFile.Model model:
                yield return ("nodeIndex", model.nodeIndex);
                break;
            case MbdFile.MissionPoint missionPoint:
                if (missionPoint.nodeIndexs != null) {
                    for (int i = 0; i < missionPoint.nodeIndexs.Length; i++) {
                        yield return ($"nodeIndexs[{i}]", missionPoint.nodeIndexs[i]);
                    }
                }
                break;
            case MbdFile.CutPlane cutPlane:
                yield return ("index1", cutPlane.index1);
                yield return ("index2", cutPlane.index2);
                break;
            case MbdFile.Mover mover:
                if (mover.nodeIndexs != null) {
                    for (int i = 0; i < mover.nodeIndexs.Length; i++) {
                        yield return ($"nodeIndexs[{i}]", mover.nodeIndexs[i]);
                    }
                }
                break;
            case MbdFile.City city:
                yield return ("nodeIndex", city.nodeIndex);
                break;
            case MbdFile.QuestPoint questPoint:
                if (questPoint.nodeIndexs != null) {
                    for (int i = 0; i < questPoint.nodeIndexs.Length; i++) {
                        yield return ($"nodeIndexs[{i}]", questPoint.nodeIndexs[i]);
                    }
                }
                break;
            case MbdFile.NoWeather noWeather:
                yield return ("nodeIndex", noWeather.nodeIndex);
                break;
            case MbdFile.BusStop busStop:
                yield return ("nodeIndex", busStop.nodeIndex);
                break;
            case MbdFile.AnimatedModel animatedModel:
                yield return ("nodeIndex", animatedModel.nodeIndex);
                break;
            case MbdFile.MissionModel missionModel:
                yield return ("nodeIndex", missionModel.nodeIndex);
                break;
        }
    }

    static void WriteNodeReference(Origin origin, string field, uint value) {
        switch (origin, field) {
            case (MbdFile.Road road, "startIndex"): road.startIndex = value; break;
            case (MbdFile.Road road, "endIndex"): road.endIndex = value; break;
            case (MbdFile.Prefab prefab, _) when field.StartsWith("indexs[", StringComparison.Ordinal):
                prefab.indexs[ParseIndex(field)] = value;
                break;
            case (MbdFile.Building building, "index0"): building.index0 = value; break;
            case (MbdFile.Building building, "index1"): building.index1 = value; break;
            case (MbdFile.Building building, "index2"): building.index2 = value; break;
            case (MbdFile.Building building, "index3"): building.index3 = value; break;
            case (MbdFile.Model model, "nodeIndex"): model.nodeIndex = value; break;
            case (MbdFile.MissionPoint missionPoint, _) when field.StartsWith("nodeIndexs[", StringComparison.Ordinal):
                missionPoint.nodeIndexs[ParseIndex(field)] = value;
                break;
            case (MbdFile.CutPlane cutPlane, "index1"): cutPlane.index1 = value; break;
            case (MbdFile.CutPlane cutPlane, "index2"): cutPlane.index2 = value; break;
            case (MbdFile.Mover mover, _) when field.StartsWith("nodeIndexs[", StringComparison.Ordinal):
                mover.nodeIndexs[ParseIndex(field)] = value;
                break;
            case (MbdFile.City city, "nodeIndex"): city.nodeIndex = value; break;
            case (MbdFile.QuestPoint questPoint, _) when field.StartsWith("nodeIndexs[", StringComparison.Ordinal):
                questPoint.nodeIndexs[ParseIndex(field)] = value;
                break;
            case (MbdFile.NoWeather noWeather, "nodeIndex"): noWeather.nodeIndex = value; break;
            case (MbdFile.BusStop busStop, "nodeIndex"): busStop.nodeIndex = value; break;
            case (MbdFile.AnimatedModel animatedModel, "nodeIndex"): animatedModel.nodeIndex = value; break;
            case (MbdFile.MissionModel missionModel, "nodeIndex"): missionModel.nodeIndex = value; break;
            default:
                throw new InvalidOperationException($"未支持的节点引用字段：{origin.GetType().Name}.{field}");
        }
    }

    static int ParseIndex(string field) {
        int open = field.IndexOf('[');
        int close = field.IndexOf(']');
        return int.Parse(field.AsSpan(open + 1, close - open - 1));
    }

    // ------------------------------------------------------------------
    // 删除/重排辅助
    // ------------------------------------------------------------------

    /// <summary>
    /// 构造"旧下标 → 新下标"映射表：<paramref name="removed"/> 中的下标映射为 <see cref="None"/>，
    /// 其余按删除后的相对顺序依次递减。
    /// </summary>
    public static uint[] BuildIndexMap(uint itemCount, IEnumerable<uint> removed) {
        ArgumentNullException.ThrowIfNull(removed);
        var removedSet = new HashSet<uint>(removed);
        var map = new uint[itemCount];
        uint next = 0;
        for (uint i = 0; i < itemCount; i++) {
            map[i] = removedSet.Contains(i) ? None : next++;
        }
        return map;
    }

    /// <summary>收集属于某 origin 的节点下标（<c>node.thisOrigin == originIndex</c>）。</summary>
    public static List<uint> CollectOwnedNodeIndices(MbdFile mbd, uint originIndex) {
        ArgumentNullException.ThrowIfNull(mbd);
        var result = new List<uint>();
        for (int i = 0; i < mbd.nodes.Length; i++) {
            MbdNode? node = mbd.nodes[i];
            if (node != null && node.thisOrigin == originIndex) {
                result.Add((uint)i);
            }
        }
        return result;
    }

    /// <summary>
    /// 是否有 origin 记录直接引用节点 <paramref name="nodeIndex"/>（可排除即将删除的 origin 自身）。
    /// </summary>
    public static bool IsNodeReferencedByAnyOrigin(MbdFile mbd, uint nodeIndex, uint? excludeOriginIndex = null) {
        ArgumentNullException.ThrowIfNull(mbd);
        for (uint i = 0; i < mbd.origins.Length; i++) {
            if (excludeOriginIndex is uint exclude && i == exclude) {
                continue;
            }
            Origin? origin = mbd.origins[i];
            if (origin == null) {
                continue;
            }
            foreach ((string _, uint value) in DescribeNodeReferences(origin)) {
                if (value == nodeIndex) {
                    return true;
                }
            }
        }
        return false;
    }
}
