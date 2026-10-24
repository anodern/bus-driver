# AI 交通 P1：全图静态车道图（lane graph）

状态：M1–M4 完成，`--traffic-graph-audit` / `--traffic-graph-tests` 全绿；本文档是 P1 的验收记录与 P2/P4 集成说明。
代码：`src/core/traffic/graph/*`（纯 core，无 Godot 依赖）、`tools/BusDriver.Smoke/TrafficGraph*.cs`、`src/traffic/dev/Graph/*`、`scenes/dev/TrafficGraphTest.tscn`。

## 1. 命令

```bash
# 构建（0 error 是硬门槛）
dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release

# P1 门禁 1：合成图 + 真实图回归（69 checks）
dotnet run --project tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release -- --traffic-graph-tests
#   → TrafficGraphTests PASS/FAIL，退出码 0/1

# P1 门禁 2：真实地图全图审计
dotnet run --project tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release -- --traffic-graph-audit
#   → TrafficGraphAudit PASS/FAIL，退出码 0/1

# M1 取证用只读探针（保留，便于复核）
... -- --traffic-graph-audit profile   # 28 个 road look 全字段
... -- --traffic-graph-audit prefab    # prefab→PDD 放置验证
... -- --traffic-graph-audit offsets   # PDD 端口横向偏移（车道中心）
... -- --traffic-graph-audit pdd       # PDD node/curve 结构
... -- --traffic-graph-audit dirs2     # 端口方向/侧别统计
```

Godot 可视化 + 无头自检：

```bash
"D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe" \
  --path . --headless --fixed-fps 60 scenes/dev/TrafficGraphTest.tscn
#  → TrafficGraphViz PASS/FAIL，GetTree().Quit(code) 给出 0/1
# 非 headless 直接打开该场景即可看线框；可选：
#   BUSDRIVER_TRAFFIC_GRAPH_ORIGINS=26,18   只看这些 origin 的 lane
#   BUSDRIVER_TRAFFIC_GRAPH_STRIDE=3        路面折线抽稀（默认 2）
```

配色：road 启用=绿、road 禁用=深灰、connector 启用=青、connector 禁用=红、端口刻度=黄（connector 首/末采样点各一根 2.5 m 竖线）。

## 2. M1 数据结论（冻结依据）

### 2.1 road look 表（28 个，17 个在用）

`src/core/fs` 的 `road.def` 字段顺序 `roadSize;roadOffset;textureLeft;textureRight;doubleWLine;whiteStyle;centerLine;useWhiteHalf;laneCountLeft;laneCountRight;oneWay;name`。在用 look 与 MBD 全图统计（1216 条 road，149035 m）：

| look | name | roadSize | roadOffset | laneCountL/R | oneWay | roads | km |
|---|---|---|---|---|---|---|---|
| 1 | city 2_l_OneWay | 4.5 | 0 | 2/2 | 是 | 49 | 5.08 |
| 2 | city 4_s4.5 | 9 | 2.25 | 1/1 | 否 | 346 | 37.97 |
| 3 | city 4_OneWay | 9 | 0 | 3/3 | 是 | 143 | 15.91 |
| 4 | city 9_s4.5 | 18 | 2.25 | 3/3 | 否 | 200 | 32.51 |
| 5 | hw 9_s4.5 | 18 | 2.25 | 3/3 | 否 | 72 | 11.38 |
| 9 | hw 4 | 6.75 | 0 | 1/1 | 否 | 126 | 18.99 |
| 10 | city 2_r_OneWay | 4.5 | 0 | 1/1 | 是 | 37 | 2.82 |
| 14 | city 2_no_lines | 4.5 | 0 | 1/0 | 是 | 10 | 0.36 |
| 15 | city 4_s4.5_no_lin | 9 | 2.25 | 1/0 | 否 | 24 | 4.88 |
| 16 | city 2_r_OneWay_no_lin | 4.5 | 0 | 1/0 | 是 | 75 | 6.77 |
| 18 | hw 9_s4.5_no_lin | 18 | 2.25 | 3/0 | 否 | 26 | 4.32 |
| 19 | hw 4_no_lin | 6.75 | 0 | 1/1 | 否 | 1 | 0.14 |
| 20 | hw 4_s4.5_no_lin | 9 | 2.25 | 1/0 | 否 | 23 | 1.93 |
| 22 | city 2_l_OneWay_no_lin | 4.5 | 0 | 2/0 | 是 | 20 | 1.35 |
| 23 | city 4_OneWay_no_lin | 9 | 0 | 3/0 | 是 | 4 | 0.19 |
| 24 | city 4_s4.5_white | 9 | 2.25 | 1/1 | 否 | 42 | 3.63 |
| 25 | city 4_s4.5_str | 9 | 2.25 | 1/1 | 否 | 18 | 0.82 |

未用 look：0, 6, 7, 8, 11, 12, 13, 17, 21, 26, 27 → `verified=false`、不生成任何 lane。

### 2.2 车道中心：从 PDD 端口反投影（决定性证据）

对每个 prefab 实例，用验证过的放置变换把 PDD 节点映射回 MBD 节点，把该节点相接的 PDD 曲线端点投影到 road 节点的局部横向轴：

- 1099 个端口附着（inLane=557 / outLane=542），`nodeWithoutRoad=0`；
- 纵向残差 `max|long| = 0.002 m`、高差 `max|height| = 0.000 m` —— 证明 `inLane[k]` 是"从该节点出发的曲线"（曲线 start 在节点）、`outLane[k]` 是"回到该节点的曲线"（曲线 end 在节点）；
- 各 look 的横向偏移分布全部落在 4.5 m 栅格上，与 `src/roads/RoadLineUvMapper.cs` 里写死的 4.5/9/13.5 车道线常量一致。

由此冻结：

```
车道宽 laneWidth = 4.5 m
车道中心  centre_k = roadOffset + 4.5 * (k + 0.5)   k = 0..lanesPerSide-1，两侧镜像
双向 look：lanesPerSide = laneCountLeft（_no_lin 变体 laneCountRight=0，车道数不变）
单向 look：lanesPerSide = ceil(laneCountLeft / 2)，且每个 look 的两侧都铺同向车道
             （名称里的 2/4 与观测偏移一致：look 1/14/22 = 1 lane/侧，look 3/23 = 2 lane/侧）
```

实测偏移示例：look 2/24/25 = ±4.50；look 4/5/18 = ±4.50/±9.00/±13.50；look 9/19 = ±2.25；look 1/14/22 = ±2.25；look 3 = ±2.25/±6.75；look 10 = −2.25（样本少）、look 16 = −2.25 主导（样本少）。弱样本 look（10/16/19/23/25）用 `laneCountLeft` 交叉核对后才冻结，`Notes` 里标了"weak port sample"。

### 2.3 行车方向

`dirs2` 统计（按 look/角色/侧别）：

- 双向 look（2/4/5/9/15/18/20/24）呈现严格模式：`in@start` 只出现在 −lateral 侧、`in@end` 只在 +lateral 侧、`out@start` 只在 +lateral 侧、`out@end` 只在 −lateral 侧 ⇒ MBD 节点 `direction` 是 start→end 的前进切线（与 `RoadMeshGenerator` 的 C1/C2 一致），**+lateral 侧 = start→end（右侧通行，RHT）**。
- 单向 look：1/22/23 在两侧都是 `in@end`+`out@start`（start→end）；look 14 两侧都是 `in@start`+`out@end`（end→start）；look 16 混合、look 10 只有一侧。⇒ **单向路的实际行车方向是逐 road 的，不能按 look 冻结**。

实现：单向 road 在 bake 时用"端口匹配计数"对 forward/backward 两个假设打分，得分高者胜；打平/无证据 ⇒ 该 road 全部 lane `AiForbidden`（不猜）。这是 **road-local** 判断：

- `oneWay forward=62 backward=6 unverified=70`（只计可通行 road；NoTraffic 的 270 条不计）。
- 保守代价：70 条 road / 178 条 lane 进入禁用；后续可用"邻居链方向传播"减少，但 P1 不引入未经验证的传播。

### 2.4 prefab（PDD）世界变换（冻结）

- 节点映射：`pddToMbd[(i - prefab.nodeIndex + count) % count] = prefab.indexs[i]`，其中 `count = pdd.nodeCount`。117/117 实例通过验证，残差 0.000 m。
- 旋转：`R = Ry(-prefab.rotY) * Rz(-prefab.rotZ)`（度；`rotY` 在解析时已取负；全部 117 个实例 `rotZ = 0`）。
- 平移：`T = mbd.nodes[map[anchor]].position - R * pdd.node[anchor].pos`，anchor = `prefab.indexs[prefab.nodeIndex]`。
- 结论：`world(p) = T + R * p`，与 `src/world/PrefabSpawner.cs` 的锚点/局部偏移约定等价（但这里是纯数值实现，不经过 Godot 节点）。
- 2 节点 prefab 有 16 个：位置拟合是退化的（绕轴 roll 不可辨），闭式旋转+单点平移仍然精确；bake 只用这个闭式变换，不用拟合。

## 3. 图规模与审计数字（真实地图 `/map/bus1.mbd`）

一次 bake（单线程，load 时）：`buildMs≈120–150`，`version=1031688551`，`lanes=5779 (road 3918 + connector 1861)`，`samples=317362`，`spatialCells=3915`。

构建报告：

```
nodes=16547 roads=1216 roadsWithProfile=1216 roadsWithoutProfile=0 degenerateRoads=0
prefabs=117 placements=117 missingPdd=0 invalidMapping=0 connectorCurves=1861
lanes road=3918 connector=1861 total=5779 samples=317362 zeroLength=0 spatialCells=3915
forbidden road=1852 connector=28
  forbiddenReason road: terrain=1204 noTraffic=470 oneWayUnverified=178 other=0
  forbiddenReason connector: noPort=0 continuationAmbiguous=0 propagated=28 duplicate=0 other=0
ports unmatched=0 ambiguous=0 duplicateConnectors=0 continuations=2914 ambiguousContinuations=0
```

结构审计（全部为硬失败项，当前全 0）：

```
weakComponents=450 emptyComponents=417 deadEndLanes=28 connectorsWithoutEdges=0
badSampleOrder=0 nonFiniteSamples=0 nonUnitForwards=0
outOfRangeEdges=0 selfLoops=0 asymmetricEdges=0 unfindableLanes=0
ambiguousOrUnmatchedEnabled=0
enabledLanes=3899 largestComponent=3769 (65.2% of lanes) forbiddenDeadEnds=419 spawnableLanes=2056
```

### 3.1 禁用原因分解（P4 问题 1）

| 类别 | lane 数 | 说明 |
|---|---|---|
| road · terrain-only（`Road.Flag.Terrain`） | 1204 | 地形路，永不通行 |
| road · NoTraffic | 470 | 作者标记禁行（含 city/hw 的 no_traffic 段） |
| road · 单向方向未证 | 178 | 端口无证据，保守禁用（70 条 road） |
| road · 其他 | 0 | 无 |
| **road 合计** | **1852** | 与 `forbidden road=1852` 一致 |
| connector · 端口无匹配/歧义 | 0 | 全部 1861 条曲线端口都唯一匹配 |
| connector · 延续歧义 | 0 | |
| connector · 继承禁用 | 28 | 后继指向禁用 road lane（propagated） |
| connector · 重复 | 0 | |
| **connector 合计** | **28** | |

### 3.2 每 look 覆盖率（P4 问题 2）

口径：`expected = roads × lanesPerSide × 2`（单向路两侧都铺同向 lane，所以也是 ×2）；`enabled` = AI 可通行 lane；`forbidden` = 已烘焙但 `AiForbidden`。**差额不是统计漏计，全部是禁用 lane**（look 2 的 250 = 117 terrain + 8 NoTraffic roads × 2）。

| look | roads | expected | enabled | forbidden | spawnable | verified |
|---|---|---|---|---|---|---|
| 1 | 49 | 98 | 12 | 86 | 6 | 是 |
| 2 | 346 | 692 | 442 | 250 | 434 | 是 |
| 3 | 143 | 572 | 108 | 464 | 67 | 是 |
| 4 | 200 | 1200 | 684 | 516 | 666 | 是 |
| 5 | 72 | 432 | 318 | 114 | 318 | 是 |
| 9 | 126 | 252 | 138 | 114 | 135 | 是 |
| 10 | 37 | 74 | 12 | 62 | 3 | 是（弱样本） |
| 14 | 10 | 20 | 0 | 20 | 0 | 是 |
| 15 | 24 | 48 | 0 | 48 | 0 | 是 |
| 16 | 75 | 150 | 16 | 134 | 4 | 是（弱样本） |
| 18 | 26 | 156 | 156 | 0 | 156 | 是 |
| 19 | 1 | 2 | 2 | 0 | 2 | 是（弱样本） |
| 20 | 23 | 46 | 36 | 10 | 36 | 是 |
| 22 | 20 | 40 | 8 | 32 | 4 | 是 |
| 23 | 4 | 16 | 16 | 0 | 12 | 是（弱样本） |
| 24 | 42 | 84 | 82 | 2 | 73 | 是 |
| 25 | 18 | 36 | 36 | 0 | 24 | 是（弱样本） |
| **合计** | 1216 | **3918** | **2066** | **1852** | 1940(+116 connector) | |

look 14/15 全禁用（NoTraffic+terrain），satellite look 10/16 只启用少量 lane —— 这是地图内容，不是 profile 缺陷。

### 3.3 可用网络结构（P4 问题 3）

- `weakComponents = 450`：把 lane 当无向节点求弱连通分量（CSR 后继+前驱都算边）。
- `emptyComponents = 417`：分量内**没有任何 AI 可用 lane**（全是禁用 lane，典型是 terrain/NoTraffic 孤岛或单向未证的孤立段）。即 450 个分量里只有 **33 个**含有可通行 lane。
- 最大非空分量：**3769 lane = 全部 lane 的 65.2%**（`largestComponent` 也是 3769 —— 最大的分量就是主路网）。其余 32 个非空分量是零散小片区（由 NoTraffic/terrain 或单向未证断开），P4 若要全图连通需要后续"单向链传播"或人工 override。
- 死端：`deadEndLanes = 28` 是**启用的合法终点**（有前驱、无后继；按定义统计）；另有 `forbiddenDeadEnds = 419`（禁用 lane 的死端）。P1 不把死端当错误，SCC/环检测见 audit 的弱分量。
- P4 随机出生点规则（`length ≥ 30 m`、至少一个启用后继、非禁用）：**2056 条 lane 可出生**，其中 road 1940（按 look：2→434、4→666、5→318、18→156、9→135、24→73、3→67、20→36、25→24、23→12、1→6、16→4、22→4、10→3、19→2）与 connector 116。规则常量 = `TrafficGraphAudit.SpawnMinLength`。

## 4. 公共 API（P2/P3/P4 使用）

`src/core/traffic/graph/`（命名空间 `BusDriver.Core.traffic.graph`，纯 core）：

- `LaneKind : byte { Road=0, Connector=1 }`
- `struct Lane`：`Id, Kind, Length, Width, SpeedLimit, LeftLane, RightLane, FirstSample, SampleCount, AiForbidden, SourceOrigin, SourcePddNode, StopLineS, MaxAbsCurvature, SuccessorStart/Count, PredecessorStart/Count, JunctionId, LookId, LateralSide`。
- `readonly struct LaneFrame { Position, Forward, Right, Up, S }`、`readonly struct LaneSample { Position, Forward, S }`。
- `sealed class TrafficLaneGraph`：`Version`、`LaneCount`、`Lanes`、`Samples`、`Successors`、`Predecessors`（CSR，按 `Lane.SuccessorStart/Count` 切片）、`SpatialCellCount`、`TryGetLane`、`TryGetSamples`、`TryGetFrame(laneId, s, out frame)`（s 自动 clamp，退化/NaN 返回 false）、`TryGetSuccessors/TryGetPredecessors`、`FindNearestLane(Vec3, maxDistance, upAxisFilter=0)`（用全几何 bbox 的 64 m 网格；内部缓冲非线程安全；`upAxisFilter>0` 时过滤 |Δy|）。
- `TrafficLaneGraphBuilder`（公开逐 lane 构建入口，供 P2 headless 测试造小图）：`AddLane(kind, samples, width, speedLimit, junctionId=-1, aiForbidden=false, sourceOrigin=-1, sourcePddNode=-1, stopLineS=-1, lookId=Lane.NoLook, lateralSide=0)`、`AddSuccessor/AddPredecessor/SetNeighbours/SetAiForbidden/SetJunctionId/Build()`；Build 后不可变。
- `TrafficGraphBuilder.Build(MbdFile)` / `Build(MbdFile, ReadOnlySpan<TrafficRoadProfile>)` → `TrafficGraphBuildResult { Graph, Report }`。单线程、只读、可重复构建（同输入 → 同 `Lane.Id` 顺序）。
- `TrafficRoadProfiles`：冻结表（28 行，`Verified` 标记），`TryGet/Get/All`，`LaneWidth=4.5`，速度只有类别默认值（city 13.888889 m/s = 50 km/h，hw 22.222223 m/s = 80 km/h）。
- `TrafficGraphAudit.Run(graph, report)` → `TrafficGraphAuditResult`（含上文全部计数）。
- `TrafficGraphSource`：`ITrafficGraphSource`（P2 输入契约）适配器，`GetLane/GetSamples/GetSuccessors` 返回只读 span。因为图是 AOS、接口要 SOA，构造时一次性物化三列数组（约 9 MB / 317k 采样，仅 load 期一次，已接受）。

语义约定：

- `JunctionId`：road lane = −1；connector lane = **PDD 节点 id**（`ITrafficGraphSource` 注释指定，P2 arbiter 拿它当 junction 互斥键），不是 prefab origin。
- `LeftLane/RightLane`：仅对 road lane 计算（同一 origin+方向，按 lateral 排序；前进方向左=更小 lateral，反向左=更大 lateral）。connector 为 −1。
- `StopLineS = -1`（数据里没有可靠停止线来源，不伪造）。
- `MaxAbsCurvature` 由 bake 时采样切线计算（1/m）。
- `Version`：**内容哈希**（FNV-1a，混入 lane 表关键字段 + 每 4 个采样点位置/切线 + 末点）。同一份图内容稳定、内容变化即变；32 位有碰撞可能，语义是"同一数据源的变更检测"，不是单调构建计数器、不保证跨地图唯一。

## 5. 已知限制与缺口

1. **单向链方向未传播**：70 条 road / 178 lane 因 road-local 无证据而禁用。可选的改进：沿 PDD 拓扑/相邻链传播已证方向；P1 不引入未验证传播，宁缺勿猜。
2. **速度只有类别默认值**：MBD/road_look 无速度数据，`SpeedLimit` 是文档化默认值（city 50、hw 80 km/h），P2 需要按车辆/路段规则覆盖。
3. **无停止线/信号绑定**：`StopLineS=-1`；PDD `Light` 数组已解析但未建立 lane↔signal group 关系（P3 任务）。
4. **冲突区（conflict-area）未建**：connector 的交叉冲突集合留给 P2 arbiter（目前用 `JunctionId` 做整节点互斥）。
5. **`FindNearestLane` 用采样点而非线段**：最大误差 ≤ 采样弦高（≤5 cm），对 P4 出生点足够；若 P2 需要亚厘米级，可加线段投影。
6. **适配器物化 9 MB**：`TrafficGraphSource` 一次性 SOA 复制；若内存敏感可改为分块/索引视图。
7. **2 节点 prefab 的 roll 退化**：闭式旋转不依赖拟合，bake 不受影响；但若将来对 prefab 变换做几何拟合需要方向约束。

## 6. 下一步（P2/P4 衔接）

- P2：直接用 `TrafficGraphSource` 建列；`AiForbidden` 的 lane 仍可在列里，但不要 spawn；出生点用 `TrafficGraphAudit` 的规则（≥30 m、有启用后继、非禁用）。
- P2 arbiter：`JunctionId` = PDD 节点 id，整节点互斥；冲突区细化是 P2 自有工作。
- P4 场景集成：`scenes/dev/TrafficGraphTest.tscn` 可作调试叠加层；`BUSDRIVER_TRAFFIC_GRAPH_ORIGINS` 聚焦单区域。
- 可选 P1.1：单向链传播 + 停止线/信号绑定 + 冲突区候选（需要 PDD `Light`/`lightTime` 语义解码）。
