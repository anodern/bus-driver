# AI 交通 P1：全图静态车道图（lane graph）

状态：M1–M4 完成，`--traffic-graph-audit` / `--traffic-graph-tests` 全绿；本文档是 P1 的验收记录与 P2/P4 集成说明。
代码：`src/core/traffic/graph/*`（纯 core，无 Godot 依赖）、`tools/BusDriver.Smoke/TrafficGraph*.cs`、`src/traffic/dev/Graph/*`、`scenes/dev/TrafficGraphTest.tscn`。

## 1. 命令

```bash
# 构建（0 error 是硬门槛）
dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release

# P1 门禁 1：合成图 + 真实图回归（85 checks）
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
... -- --traffic-graph-audit oneway    # 每条单向路的端口/延续证据与 fwd/bwd 打分 + 冲突清单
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

实现：单向 road 在 bake 时用"端口匹配计数"对 forward/backward 两个假设打分，得分高者胜；打平/无证据 ⇒ 该 road 全部 lane `AiForbidden`（不猜）。证据有三个来源：

1. prefab 端口（`inLane`/`outLane` 在节点平面上的 lateral 与方向）；
2. **road-chain 延续**：同节点上已烘焙的相邻 road lane，要求 lateral 重合（≤0.3 m）且方向一致（dot ≥ cos10°）；
3. **fixpoint 传播**：每轮把新证实的 one-way road 烘焙，其 lane 立刻成为下一轮证据（单向路网是独立链/环，顺序无关，最多 8 轮收敛）。

这是 **road-local** 判断：

- `oneWay forward=105 backward=0 unverified=19 ambiguous=1`（只计可通行 road；NoTraffic 的 20 条 look14 不计）。
- 未证 19 条集中在 look 10 的孤立尽头（18 条，两端都无端口/邻居）与 1 条 look 3 链中断（origin 5480）；1 条 look 3 端口与延续证据冲突（origin 316，fwd=4/bwd=3）⇒ 冲突即禁用，不取大者。
- 保守代价：19 条 road / 44 条 lane 仍禁用（较上一版 70 条 road / 178 条 lane 大幅减少）。
- look 14 的 10 条 road 全部是 NoTraffic（20 lane 全禁用，不进方向统计），因此全局 `backward=0`。

#### 2.3.1 剩余无证据明细（`--traffic-graph-audit oneway` 可复现）

| 类型 | road | 缺哪条证据 |
|---|---|---|
| look 10 孤立链/尽头 | 1693, 1694, 1695, 4526–4534, 4548–4551, 4552, 4885（18 条） | 两端节点 `ports=0` 且没有已证 lane 延续（多数 `startLanes=endLanes=0`；少数端点的 2 条 endLane 也全部是未证 look10，按 soundness 规则不能互证） |
| look 3 链中断 | 5480 | 两端 `ports=0`，`startLanes=endLanes=0` |
| look 3 证据冲突 | 316 | start 节点 3 个端口方向全部 `dot=-1`（支持 backward），end 节点 4 条 endLane（支持 forward）→ fwd=4/bwd=3，冲突不取大者 |

这些都是地图边缘/断头小段，没有可判定的绝对方向证据；P1 不引入"按 look 名/整体网络假设"的传播。要恢复只能人工 override 或更完整的拓扑证据（例如 PDD `Light`/`lightTime` 或路口编号语义）。


### 2.4 prefab（PDD）世界变换（冻结）

- 节点映射：`pddToMbd[(i - prefab.nodeIndex + count) % count] = prefab.indexs[i]`，其中 `count = pdd.nodeCount`。117/117 实例通过验证，残差 0.000 m。
- 旋转：`R = Ry(-prefab.rotY) * Rz(-prefab.rotZ)`（度；`rotY` 在解析时已取负；全部 117 个实例 `rotZ = 0`）。
- 平移：`T = mbd.nodes[map[anchor]].position - R * pdd.node[anchor].pos`，anchor = `prefab.indexs[prefab.nodeIndex]`。
- 结论：`world(p) = T + R * p`，与 `src/world/PrefabSpawner.cs` 的锚点/局部偏移约定等价（但这里是纯数值实现，不经过 Godot 节点）。
- 2 节点 prefab 有 16 个：位置拟合是退化的（绕轴 roll 不可辨），闭式旋转+单点平移仍然精确；bake 只用这个闭式变换，不用拟合。

## 3. 图规模与审计数字（真实地图 `/map/bus1.mbd`）

一次 bake（单线程，load 时）：`buildMs≈120–220`，`version=229784018`，`lanes=5779 (road 3918 + connector 1861)`，`samples=317362`，`spatialCells=3915`。

构建报告：

```
nodes=16547 roads=1216 roadsWithProfile=1216 roadsWithoutProfile=0 degenerateRoads=0
prefabs=117 placements=117 missingPdd=0 invalidMapping=0 connectorCurves=1861
lanes road=3918 connector=1861 total=5779 samples=317362 zeroLength=0 spatialCells=3915
forbidden road=1718 connector=24
  forbiddenReason road: terrain=1204 noTraffic=470 oneWayUnverified=44 other=0
  forbiddenReason connector: noPort=0 continuationAmbiguous=0 propagated=24 duplicate=0 other=0
ports unmatched=0 ambiguous=0 duplicateConnectors=0 continuations=2928 ambiguousContinuations=0
oneWay forward=105 backward=0 unverified=19 ambiguous=1
junctions=308 maxJunctionLanes=16 connectorsWithoutJunction=9
junctionInterior propagated=1295 ambiguous=130 unresolved=9
linkContinuity brokenLinksDropped=0 brokenLinkMaxGap=0.00
```

结构审计（全部为硬失败项，当前全 0）：

```
weakComponents=446 emptyComponents=414 deadEndLanes=31 connectorsWithoutEdges=0
badSampleOrder=0 nonFiniteSamples=0 nonUnitForwards=0
outOfRangeEdges=0 selfLoops=0 asymmetricEdges=0 unfindableLanes=0
ambiguousOrUnmatchedEnabled=0
sampleForwardOpposed=0 successorLinks=5445 brokenSuccessorLinks=0
successorGapP50=0.000 successorGapP95=0.000 successorGapMax=0.014
distinctJunctions=308 maxJunctionLanes=16 connectorsWithoutJunction=9
junctionInterior connectorWithJunctionId=1852 interiorSegments=1295 unmarkedInterior=0
  junctionsWithUnmarkedInterior=0
enabledLanes=4037 largestComponent=3765 (65.1% of lanes) forbiddenDeadEnds=412 spawnableLanes=2233
```

### 3.1 禁用原因分解（P4 问题 1）

| 类别 | lane 数 | 说明 |
|---|---|---|
| road · terrain-only（`Road.Flag.Terrain`） | 1204 | 地形路，永不通行 |
| road · NoTraffic | 470 | 作者标记禁行（含 city/hw 的 no_traffic 段） |
| road · 单向方向未证 | 44 | 端口/延续无证据或证据冲突，保守禁用（19 条 road + 1 条冲突 road） |
| road · 其他 | 0 | 无 |
| **road 合计** | **1718** | 与 `forbidden road=1718` 一致 |
| connector · 端口无匹配/歧义 | 0 | 全部 1861 条曲线端口都唯一匹配 |
| connector · 延续歧义 | 0 | |
| connector · 继承禁用 | 24 | 后继指向禁用 road lane（propagated） |
| connector · 重复 | 0 | |
| **connector 合计** | **24** | |

### 3.2 junction 身份（P2 整路口互斥键）

`Lane.JunctionId` 必须**全图唯一**：旧实现直接用 prefab 内 PDD 节点下标（0..3），跨 117 个 prefab placement 复用，全图只有 4 个 distinct 值 → P2 `WholeJunctionMutex` 把全图当 4 个巨型路口（realmbench：denials 161814、16.1% 车长期停驶）。现按 `(prefab placement 的 originIndex, 该 placement 内的 PDD 节点下标)` 注册成**稠密 id**（`id = 注册顺序`，确定性，同一次 Build 内唯一），修后：

```
distinctJunctions=308 maxJunctionLanes=16 connectorsWithoutJunction=9
-- junction identity (connectors) distinct=308 maxLanes=16 top5=j0:16, j...:16
```

- 携带 JunctionId 的 connector = **1852/1861**（557 条端口出向曲线 + 1295 条经链传播获得 id 的路口内部段），308 个物理路口。
- `connectorsWithoutJunction=9` = 没有任何带 id 入口链可达的孤立 connector（无端口起点、链首也不可达），P2 视为普通 lane；`SourcePddNode` 保留原始 PDD 节点下标。
- 语义（写死，与 P2 一致）：road lane = −1；connector 携带"该 lane **出发**节点对应物理路口"的 id（内部段由链首入口继承）。P2 在"接近非路口车道末端"时看目标后继的 `JunctionId` 登记请求，因此进入路口的第一条 connector 必须带 id —— 当前实现正好如此。
- 一个 prefab placement（一个物理路口 footprint）可能对应多个 id（每个端口节点一个，如 origin 6564 的 280/281）：取向是"最小互斥粒度"，代价是**内部段被多个入口链共享时只能归属其中一个**（见 §3.6 的歧义计数与保守策略）。若 P4 后续观察到"不同入口方向在路口内部重叠"，可改为按 placement 注册 footprint 级 id（一个 placement 一个 id），语义改动需 Lead 批准。

### 3.3 每 look 覆盖率（P4 问题 2）

口径：`expected = roads × lanesPerSide × 2`（单向路两侧都铺同向 lane，所以也是 ×2）；`enabled` = AI 可通行 lane；`forbidden` = 已烘焙但 `AiForbidden`。**差额不是统计漏计，全部是禁用 lane**（look 2 的 250 = 117 terrain + 8 NoTraffic roads × 2）。

| look | roads | expected | enabled | forbidden | spawnable | verified |
|---|---|---|---|---|---|---|
| 1 | 49 | 98 | 50 | 48 | 48 | 是 |
| 2 | 346 | 692 | 442 | 250 | 434 | 是 |
| 3 | 143 | 572 | 176 | 396 | 156 | 是 |
| 4 | 200 | 1200 | 684 | 516 | 666 | 是 |
| 5 | 72 | 432 | 318 | 114 | 318 | 是 |
| 9 | 126 | 252 | 138 | 114 | 135 | 是 |
| 10 | 37 | 74 | 28 | 46 | 25 | 是（弱样本） |
| 14 | 10 | 20 | 0 | 20 | 0 | 是 |
| 15 | 24 | 48 | 0 | 48 | 0 | 是 |
| 16 | 75 | 150 | 24 | 126 | 20 | 是（弱样本） |
| 18 | 26 | 156 | 156 | 0 | 156 | 是 |
| 19 | 1 | 2 | 2 | 0 | 2 | 是（弱样本） |
| 20 | 23 | 46 | 36 | 10 | 36 | 是 |
| 22 | 20 | 40 | 12 | 28 | 12 | 是 |
| 23 | 4 | 16 | 16 | 0 | 12 | 是（弱样本） |
| 24 | 42 | 84 | 82 | 2 | 73 | 是 |
| 25 | 18 | 36 | 36 | 0 | 24 | 是（弱样本） |
| **合计** | 1216 | **3918** | **2200** | **1718** | 2117(+116 connector) | |

look 14/15 全禁用（NoTraffic+terrain），satellite look 10/16 只启用少量 lane —— 这是地图内容，不是 profile 缺陷。

### 3.4 可用网络结构（P4 问题 3）

- `weakComponents = 446`：把 lane 当无向节点求弱连通分量（CSR 后继+前驱都算边）。
- `emptyComponents = 414`：分量内**没有任何 AI 可用 lane**（全是禁用 lane，典型是 terrain/NoTraffic 孤岛或单向未证的孤立段）。即 446 个分量里只有 **32 个**含有可通行 lane。
- 最大非空分量：**3765 lane = 全部 lane 的 65.1%**（`largestComponent` 也是 3765 —— 最大的分量就是主路网）。其余 31 个非空分量是零散小片区（由 NoTraffic/terrain 或单向未证断开），P4 若要全图连通需要后续"单向链传播"或人工 override。
- 死端：`deadEndLanes = 31` 是**启用的合法终点**（有前驱、无后继；按定义统计）；另有 `forbiddenDeadEnds = 412`（禁用 lane 的死端）。P1 不把死端当错误，SCC/环检测见 audit 的弱分量。
- P4 随机出生点规则（`length ≥ 30 m`、至少一个启用后继、非禁用）：**2233 条 lane 可出生**，其中 road 2117（按 look：2→434、4→666、5→318、18→156、3→156、9→135、24→73、1→48、20→36、10→25、25→24、16→20、22→12、23→12、19→2）与 connector 116。规则常量 = `TrafficGraphAudit.SpawnMinLength`。

### 3.5 几何一致性缺陷与修复（task-11）

sim-core 在 P4 真实图长跑（N=1000 × 36000 tick）里测到 1 处同链重叠（`minGap=-2.511 m`），而 `--no-respawn` 同配置 audit=0 —— 说明是 lane 图几何问题，不是 tick 安全提交问题。定位到两个同根因缺陷：

**缺陷 A：采样 `Forward` 与位置推进方向相反（947/4037 enabled lane，923/2031 spawnable）。**
- 实证 lane 3229（`Road lateral=-1 look=4 origin=1776`）：`sample[0] pos=(3050.61,-2445.92) fwd=(-0.225,+0.974)`、`sample[1] pos=(3050.96,-2447.32)` → `step·fwd0 = -1.433`，`TryGetFrame` 在 25/50/75/100% 全部 OPPOSED；对照 lane 1694（lateral=0）`step·fwd0 = +1.904` 全程 aligned。
- 根因：`TrafficGraphBuilder.BuildSamples` 的 Bezier 参数序列永远是 `t=0→1` 升序；`travelSign < 0`（双向路左侧 lane、单向逆行路）只把 `forward` 取负，**采样位置顺序没有反转**。于是位置沿 +t 前进、朝向却是 −t。
- 修法：`travelSign < 0` 时倒序遍历参数（`t` 从 1→0），位置仍用 +t 方向的 `Right` 做横向偏移（横向不镜像），`forward = -tangent`。`StartNode/EndNode/StartDirection/EndDirection` 本就按 `travelSign` 定义，修后与采样顺序一致。

**缺陷 B：successor 链接几何断裂（1166/4085 条 end→start > 1 m，最大 593.38 m）。**
- 例：`2992(len=148) → 2986(Road) 593.38 m`、`3042 → 3072 590.37 m`、`2986 → 3052 553.08 m`；近距离 `3190 → 3160 127 m`、`3229 → 927 121 m`。
- 根因与 A 相同：链接表按 `StartNode/EndNode` 建；反向 lane 的节点标签按 `travelSign` 定义，但旧采样从 +t 端开始，节点与真实端点错位，于是把几何上相距数百米的两条 lane 连在一起。修 A 后端点标签与采样一致，重测自动消失。
- 防御：新增 `TrafficGraphBuilder.PruneDiscontinuousLinks`（`LinkContinuityTolerance = 0.5 m`），任何 end→start > 0.5 m 的链接**丢弃并计数**（`report.BrokenLinksDropped` / `report.BrokenLinkMaxGap` + 示例行），绝不静默保留"链接但不可达"。本次真实图 0 条触发，但为未来地图/合成图兜底。

**审计与测试加固（硬失败项）：**
- `TrafficGraphAudit` 新增 `OpposedSampleSteps`（相邻采样位置差分与 forward 点积 ≤0 且与下一 forward 也 ≤0 则计数）、`SuccessorLinks` / `BrokenSuccessorLinks` / `SuccessorGapP95` / `SuccessorGapMax`；`OpposedSampleSteps>0` 或 `BrokenSuccessorLinks>0` 直接 Fail。
- `--traffic-graph-tests` 增加 `synthetic/opposed-forward-rejected`（反向 forward 必须被审计拒绝），`synthetic/zero-length-cycle` 改为几何闭合的 U 型环，`realmap/bake-and-audit` 增加 5 条断言（forward 对齐、链接连续、gap max ≤ 0.5 m、无丢弃链接）→ **85 checks**。

**修前 → 修后（真实地图）：**

| 指标 | 修前 | 修后 |
|---|---|---|
| `sampleForwardOpposed` | 947 | **0** |
| 断裂 successor 链接（>1 m） | 1166 / 4085 | **0 / 5445** |
| successor gap p95 / max | 593.38 m（max） | **0.000 m / 0.014 m** |
| `continuations`（road 续接） | 2914 | 2928 |
| `version` | 1497123251 | 1421707588 |
| lanes / enabled / spawnable / forbidden | 5779 / 4037 / 2233 / 1742 | 不变 |
| `TrafficGraphTests` | 75 checks | **85 checks PASS** |

lane 的 id 与集合不变（只改采样顺序/端点标签一致性），所以 lanes/spawnable 不变是预期；若未来地图触发链接裁剪，spawnable 应随"显式禁用"下降，而不是保留坏链接。

### 3.6 路口内部 connector 的 JunctionId 传播（task-12）

**现象**：`connectorLanes=1861`，但只有 557 条端口出向 connector 带 `JunctionId`（入口段）。prefab 内部段（起点不是端口节点的曲线）为 −1，P2 整路口互斥只看 `JunctionId >= 0` → 内部段上的车互相不可见。sim-core 在 N=1000 × 36000 tick 里抓到唯一 1 处重叠（minGap=-2.511 m），定位例子：路口 280（origin 6564）入口段 1671/1672=280，内部段 1674/1694/1699/1695/1700/1701 全 −1，且 1695/1700 为双前驱 merge、几何互相覆盖（横向 1.2 m vs 车道宽 4.5 m）；重叠对 `lane 1695 s=1.49` 与 `1694 s=22.75`。

**修法**（`TrafficGraphBuilder.PropagateJunctionIds`，Phase 4c，在 `LinkCurveChains`/链接裁剪之后、回写 `Lane.JunctionId` 之前）：从带 id 的入口 connector 出发，沿 connector→connector successor 链 BFS 传播同一 id，遇到 road lane（链已离开路口 footprint）即停。确定性：seed 与扩展都按 lane id（插入）顺序，**先到先得**；同一内部段被两个不同路口 id 触达时计入 `AmbiguousInteriorJunctions`（示例写入 report examples），不按"更像哪个"乱选。传播后统一 `SetJunctionId/SetSourcePddNode` 回写已 AddLane 的 lane（`AddLane` 在端口附着之前，必须回写）。

**选择与理由（歧义 130 条）**：一个 prefab placement 的多个端口节点各有独立 id（如 origin 6564 的 280/281），内部段被不同入口链共享时只能归属其中一个。保守处理 = 保留先到 id（不做几何/随机挑选），并把 `ambiguous=130` 打进审计与文档；没有采用"把歧义 connector 标 AiForbidden"（会切断路口内部通行），也没有单方面改成 placement 级 footprint id（语义变更需 Lead 批准）。若后续长跑在**不同入口方向**间再出现重叠，首选方案是 footprint 级 id（一个 placement 一个 id，130 歧义归零、跨入口互斥完整，代价是互斥粒度变粗）。

**数字**：

| 指标 | 修前 | 修后 |
|---|---|---|
| `connectorWithJunctionId` | 557 / 1861 | **1852 / 1861** |
| `junctionInteriorConnectorsWithoutId`（sim-core 口径） | 1295 | **0** |
| `junctionsWithUnmarkedInteriorSegments` | 270 / 308 | **0 / 308** |
| `unmarkedInterior`（可达内部段） | 1295 | **0** |
| 传播获得 id 的内部段 | — | 1295 |
| 歧义内部段（多入口共享） | — | 130（显式计数） |
| 无端口可达的孤立 connector | — | 9（P2 当普通 lane） |
| `distinctJunctions` / `maxJunctionLanes` | 308 / 3 | 308 / **16** |
| `version` | 1421707588 | 229784018 |
| lanes / enabled / spawnable / forbidden | 5779 / 4037 / 2233 / 1742 | **不变** |
| `TrafficGraphTests` | 85 checks | **93 checks PASS** |

sim-core 独立验证（version=229784018，raw 矩阵 N=200/500/1000 × w=1/2/4）：四门禁全 PASS，N=1000 长跑 `audit=0`（修前 minGap=-2.511 m 的重叠消失），跨 worker hash 全等。副作用：整路口互斥真正覆盖全程后吞吐下降（stopped% 5.5/14.2/25.3 → 15.5/36.2/50.6），属"保守整路口互斥"的固有代价，P4 记录为配额/仲裁建议。

## 4. 公共 API（P2/P3/P4 使用）

`src/core/traffic/graph/`（命名空间 `BusDriver.Core.traffic.graph`，纯 core）：

- `LaneKind : byte { Road=0, Connector=1 }`
- `struct Lane`：`Id, Kind, Length, Width, SpeedLimit, LeftLane, RightLane, FirstSample, SampleCount, AiForbidden, SourceOrigin, SourcePddNode, StopLineS, MaxAbsCurvature, SuccessorStart/Count, PredecessorStart/Count, JunctionId, LookId, LateralSide`。
- `readonly struct LaneFrame { Position, Forward, Right, Up, S }`、`readonly struct LaneSample { Position, Forward, S }`。
- `sealed class TrafficLaneGraph`：`Version`、`LaneCount`、`Lanes`、`Samples`、`Successors`、`Predecessors`（CSR，按 `Lane.SuccessorStart/Count` 切片）、`SpatialCellCount`、`TryGetLane`、`TryGetSamples`、`TryGetFrame(laneId, s, out frame)`（s 自动 clamp，退化/NaN 返回 false）、`TryGetSuccessors/TryGetPredecessors`、`FindNearestLane(Vec3, maxDistance, upAxisFilter=0)`（用全几何 bbox 的 64 m 网格；内部缓冲非线程安全；`upAxisFilter>0` 时过滤 |Δy|）。
- `TrafficLaneGraphBuilder`（公开逐 lane 构建入口，供 P2 headless 测试造小图）：`AddLane(kind, samples, width, speedLimit, junctionId=-1, aiForbidden=false, sourceOrigin=-1, sourcePddNode=-1, stopLineS=-1, lookId=Lane.NoLook, lateralSide=0)`、`AddSuccessor/AddPredecessor/SetNeighbours/SetAiForbidden/SetJunctionId/SetSourcePddNode/Build()`；Build 后不可变。
- `TrafficGraphBuilder.Build(MbdFile)` / `Build(MbdFile, ReadOnlySpan<TrafficRoadProfile>)` → `TrafficGraphBuildResult { Graph, Report }`。单线程、只读、可重复构建（同输入 → 同 `Lane.Id` 顺序）。
- `TrafficRoadProfiles`：冻结表（28 行，`Verified` 标记），`TryGet/Get/All`，`LaneWidth=4.5`，速度只有类别默认值（city 13.888889 m/s = 50 km/h，hw 22.222223 m/s = 80 km/h）。
- `TrafficGraphAudit.Run(graph, report)` → `TrafficGraphAuditResult`（含上文全部计数）。
- `TrafficGraphSource`：`ITrafficGraphSource`（P2 输入契约）适配器，`GetLane/GetSamples/GetSuccessors` 返回只读 span。因为图是 AOS、接口要 SOA，构造时一次性物化三列数组（约 9 MB / 317k 采样，仅 load 期一次，已接受）。

语义约定：

- `JunctionId`：road lane = −1；connector lane = 该 lane **出发**节点对应物理路口的**全局唯一稠密 id**（`(prefab placement originIndex, PDD node)` 注册，`id = 0..307`）。路口内部段（起点非端口节点）由入口链传播继承同一个 id（task-12，见 §3.6），只有 9 条无端口可达的孤立 connector 保持 −1。P2 arbiter 拿它当整路口互斥键（"接近非路口车道末端时看目标后继的 JunctionId"）。**绝不能用 PDD 文件内节点下标 0..n-1**（跨 prefab 复用，旧 bug 导致全图只剩 4 个巨型路口）。`SourcePddNode` 仍是原始 PDD 节点下标（传播段继承其链首端口节点的下标）。
- `LeftLane/RightLane`：仅对 road lane 计算（同一 origin+方向，按 lateral 排序；前进方向左=更小 lateral，反向左=更大 lateral）。connector 为 −1。
- `StopLineS = -1`（数据里没有可靠停止线来源，不伪造）。
- `MaxAbsCurvature` 由 bake 时采样切线计算（1/m）。
- `Version`：**内容哈希**（FNV-1a，混入 lane 表关键字段 + 每 4 个采样点位置/切线 + 末点）。同一份图内容稳定、内容变化即变；32 位有碰撞可能，语义是"同一数据源的变更检测"，不是单调构建计数器、不保证跨地图唯一。

## 5. 已知限制与缺口

1. **剩余单向链方向未证**：19 条 road / 44 lane 因 road-local 无证据（两端无端口/邻居）或证据冲突而禁用。这些是 look 10 的孤立尽头与 1 条 look 3 链中断；要恢复只能靠人工 override 或更强的拓扑证据（P1 宁缺勿猜）。
2. **速度只有类别默认值**：MBD/road_look 无速度数据，`SpeedLimit` 是文档化默认值（city 50、hw 80 km/h），P2 需要按车辆/路段规则覆盖。
3. **无停止线/信号绑定**：`StopLineS=-1`；PDD `Light` 数组已解析但未建立 lane↔signal group 关系（P3 任务）。
4. **冲突区（conflict-area）未建**：connector 的交叉冲突集合留给 P2 arbiter（目前用 `JunctionId` 做整节点互斥）。
5. **`FindNearestLane` 用采样点而非线段**：最大误差 ≤ 采样弦高（≤5 cm），对 P4 出生点足够；若 P2 需要亚厘米级，可加线段投影。
6. **适配器物化 9 MB**：`TrafficGraphSource` 一次性 SOA 复制；若内存敏感可改为分块/索引视图。
7. **2 节点 prefab 的 roll 退化**：闭式旋转不依赖拟合，bake 不受影响；但若将来对 prefab 变换做几何拟合需要方向约束。

## 6. 下一步（P2/P4 衔接）

- P2：直接用 `TrafficGraphSource` 建列；`AiForbidden` 的 lane 仍可在列里，但不要 spawn；出生点用 `TrafficGraphAudit` 的规则（≥30 m、有启用后继、非禁用）。
- P2 arbiter：`JunctionId` = 物理路口的全局唯一稠密 id（308 个，`maxJunctionLanes=3`），整节点互斥；冲突区细化是 P2 自有工作。
- P4 场景集成：`scenes/dev/TrafficGraphTest.tscn` 可作调试叠加层；`BUSDRIVER_TRAFFIC_GRAPH_ORIGINS` 聚焦单区域。
- 可选 P1.1：单向链传播 + 停止线/信号绑定 + 冲突区候选（需要 PDD `Light`/`lightTime` 语义解码）。
