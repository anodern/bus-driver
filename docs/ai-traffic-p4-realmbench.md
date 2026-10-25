# AI 交通 P4：真实烘焙图基准（realmbench）

本文记录 P3 基准从合成图扩展到**真实烘焙图**（`/map/bus1.mbd` → `TrafficGraphBuilder.Build`）的过程、图数据缺陷的定位与修复、最终矩阵数字、门禁判定、spawn 配额建议与已知缺口。

对应任务：task-8（sim-core）。基线合成图矩阵见 `docs/ai-traffic-p3-parallel.md`。

---

## 1. 结论

- **四门禁全 PASS**（最终图 version=229784018，冲突感知路口仲裁）：build+SoA **180.3 ms** ≪ 3000 ms；N=500 workers=4 p95 **0.131 ms** ≪ 2.0 ms；全部 9 行 `audit=0`（minGap 均 2.000 m）；同 seed 下 workers=1/2/4 状态哈希逐 N 全等（`equivalent=1`）。
- 模拟侧在真实图上**没有缺陷**：修图前出现的 N=1000 重叠（minGap=-2.511 m）在 `--no-respawn` 下消失，最终随图修复（Forward 方向 / 链路连续性 / 路口内部 JunctionId）一起归零。
- 真实图的**三处数据缺陷**由本基准定位并已由 lane-graph 修复（task-9/task-11），修复前后 stopped%、重叠、路口覆盖的量化对照见 §4。
- **路口仲裁 A/B（task-16，本轮新增）**：整路口单 holder 互斥 → 冲突感知多 holder 后，stopped% 从 **15.5% / 36.2% / 50.6%** 降到 **0.0% / 7.4% / 21.7%**（N=200/500/1000），mean speed 10.72/6.17/3.87 → **13.25/7.91/6.03 m/s**，junction denials 501 457/2 978 424/9 859 002 → **74 843/890 322/2 843 617**。根因是烘焙图**没有信号相位数据**、旧实现把每个路口当 all-way stop；详见 §5.4。
- **剩余 stopped% 的瓶颈已不是路口许可**：停驶构成中 `waitingPermit 0.6%→4.6%`、`downstreamQueue 0.0%→9.3%`（N=200→1000，占活跃车比例），继续细分冲突收益有限；主要成本是密度 + 默认后继路由造成的下游排队（见 §9/§11）。

---

## 2. 环境与命令

- CPU：16 逻辑核；Release；.NET 10；Godot 4.8 beta1 无关（纯无头 core）。
- 固定 seed `0x5EED1234`；dt = 1/30 s；tick 数 36000（= 20 分钟模拟时间），warmup 300 tick（不计入采样）。

```bash
# 构建
dotnet build tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release

# 官方 raw 矩阵（9 行：N × workers）
dotnet run --project tools/BusDriver.TrafficBench -c Release --no-build -- \
  --realmabench --vehicles 200,500,1000 --workers 1,2,4 --ticks 36000 --warmup 300 \
  --out bench-output/real-map-bench

# cleaned 子图 A/B（过滤 forbidden/反向 lane，裁剪 gap>1m 链接）
dotnet run --project tools/BusDriver.TrafficBench -c Release --no-build -- \
  --realmabench --cleaned-graph --vehicles 200,500,1000 --workers 1,4 --ticks 36000 --warmup 300 \
  --out bench-output/real-map-bench-clean

# churn 稳定性（每秒 20 辆 despawn+respawn，20 分钟）
dotnet run --project tools/BusDriver.TrafficBench -c Release --no-build -- \
  --realmabench --vehicles 500 --workers 1,4 --ticks 36000 --warmup 300 --churn 20 \
  --out bench-output/churn-raw500

# 路口仲裁 A/B（task-16）：旧整路口互斥 / 旧宽度判据
dotnet run --project tools/BusDriver.TrafficBench -c Release --no-build -- \
  --realmabench --vehicles 200,500,1000 --workers 4 --ticks 36000 --warmup 300 \
  --mutex-junction --out bench-output/junction-mutex
dotnet run --project tools/BusDriver.TrafficBench -c Release --no-build -- \
  --realmabench --vehicles 200,500,1000 --workers 4 --ticks 36000 --warmup 300 \
  --conflict-lanewidth --out bench-output/junction-lanewidth
```

诊断开关：`--inspect <lane,...>`（打印 lane 元数据、采样朝向、每个后继的端到端 gap 后退出）、`--no-respawn`、`--no-stage-timing`、`--report-every <n>`、`--mutex-junction`（旧单 holder A/B）、`--conflict-lanewidth` / `--conflict-clearance <m>`（冲突判据 A/B；`--realmabench` 头部会打印冲突表统计与冲突度直方图）、`--avoid-junction-spawns`（初始 population 不在路口 lane 内生成）。

---

## 3. 被测对象与加载路径

全部走 P1 已冻结的公开入口，**未绕过、未自行 bake**：

```csharp
GamePaths.MountGameData();
GamePaths.ValidateBase(out string reason);
var mbd = new MbdFile("/map/bus1.mbd");
RoadDefLoader.EnsureLoaded();
Cache.PreLoadPrefabDef();
TrafficGraphBuildResult built = TrafficGraphBuilder.Build(mbd);   // P1
var source = new TrafficLaneGraphSource(built.Graph);             // 模拟侧 adapter
var world  = new TrafficWorld(source, settings);                  // 或 TrafficWorld(graph, settings, executor)
```

- 车辆生成：`RealMapPlan` 取**最大可用连通分量**内的 spawnable lane（规则与 P1 `TrafficGraphAudit` 一致：非 `AiForbidden`、`Length >= 30 m`、至少一个非禁用后继），每 lane 每 8 m 一个 slot，本基准**每 lane 1 辆**，round-robin 铺开（避免同 lane 堆叠把"初始化重叠"错算成 tick 重叠）。
- 生成合法性：初始 batch 用 `SkipGapCheck=true` + bench 侧世界坐标间距过滤（纵向 6.5 m、横向 2.4 m；仅当两个方向同时不足才算冲突，避免误杀相邻平行车道）；respawn 用 `SkipGapCheck=false` 且候选点再做同样的 OBB 间距测试（冲突则换下一个候选，计入 `respawnRejected`）。
- 回收：车辆驶出 sink 由模拟回收，bench 立即从候选 lane 补车（`--no-respawn` 关闭），因此 20 分钟内 `active` 恒定。

实测图规模（最终版本，`--realmabench` 头部）：`lanes=5779 samples=317362 road=3918 connector=1861 forbidden=1742`，plan：`enabledLanes=4037 spawnableLanes=2031 components=40 largestComponentEnabled=3649 totalSlots=28078`。

---

## 4. 图数据缺陷：定位 → 修复（四阶段）

同一张图在三次修复中换了三个 bake 版本，基准对每个版本都留了数字。这是本文最有价值的部分：**模拟门禁的失败直接指向图数据缺陷**。

### 阶段 A：version=1031688551 —— JunctionId 全为 -1（修前基线）

- 诊断：`connectorWithJunctionId=0 distinctJunctions=0`，但 `lanesWhoseDefaultSuccessorIsConnector=1817` → 车辆默认路由确实开进 connector，**模拟侧路口仲裁完全不激活**。
- 数字（`bench-output/real-map-provisional.csv`，N=200/500/1000 × w=1/2/4 × 36000 tick）：

| N | stopped% | mean speed (m/s) | junction grants | junction denials | heldMax | audit | p95 (w=1/2/4, ms) |
|---|---------|------------------|-----------------|------------------|---------|-------|-------------------|
| 200 | 90.5% | 0.99 | 2 776 | 6 417 043 | 4 | 0 | 0.097/0.059/0.060 |
| 500 | 94.4% | 0.61 | 2 013 | 16 513 740 | 4 | 0 | 0.122/0.120/0.110 |
| 1000 | 97.5% | 0.19 | 1 851 | 31 583 026 | 4 | 0 | 0.195/0.198/0.208 |

- 结论：**无路口许可 → 车流在 lane 末端/connector 处互相堵死**（denials 千万级、gap p50 全钉在 minGap=2.00 m）。此时 tick 性能依然很好（p95 <0.21 ms），说明瓶颈在语义不在算术。
- 处置：报 lane-graph（`TrafficGraphBuilder` 在 `AttachPorts` 之前就把 `JunctionId=-1` 传给 builder，且 `SetJunctionId` 从未被调用）。

### 阶段 B：version=1497123251 —— JunctionId 唯一化，但只标了入口段

- 诊断：`connectorWithJunctionId=557 distinctJunctions=308`（先出现过一个 `distinctJunctions=4` 的中间态：JunctionId 用的是 PDD 文件内 pnode 下标，跨 placement 复用 → 全图被当成 4 个巨型路口互斥，stopped 16.1%/mean 7.56，已当场上报）。
- 数字：

| N | stopped% | mean speed | junction grants / denials | heldMax | audit | p95 (w=1/2/4, ms) |
|---|---------|-----------|---------------------------|---------|-------|-------------------|
| 200 | 5.5% | 11.74 | 249 426 / 145 529 | 30 | 0 | 0.133/0.078/0.089 |
| 500 | 14.2% | 8.00 | 484 859 / 819 473 | 60 | 0 | 0.152/0.149/0.156 |
| 1000 | 25.3% | 5.39 | 670 840 / 3 605 446 | 110 | **1（minGap=-2.511 m）** | 0.294/0.248/0.260 |

- N=1000 出现 1 处重叠 → `overlapGate` MISS；`--no-respawn` 同配置 `audit=0`，说明**不是 tick 安全提交失败**，而是初始化/重生成/warp 类几何问题。

### 阶段 C：version=1421707588 —— Forward 方向与链路连续性修复中（重叠根因）

用 `--inspect` 与新增的两项审计定位到两个纯图缺陷：

1. **sample Forward 与位置推进方向相反**：`reversedForwardLanes=947 / reversedForwardSpawnable=923`（enabled 4037 的 23%、spawnable 2031 的 45%）。证据（`--inspect 3229`）：
   `lane 3229 kind=Road len=123.33 lateral=-1 look=4 origin=1776 junction=-1`；
   `sample[0] pos=(3050.61,-2445.92) fwd=(-0.225,0.974)`、`sample[1] pos=(3050.96,-2447.32)` → `step·fwd0 = -1.433`；`frame@0.25/0.50/0.75/1.00` 全部 `stepVsFwd=OPPOSED`。
   对照正常 lane 1694：`step·fwd0 = +1.904`，全 `aligned`。受影响 lane 均带 `lateral=-1 look=4`（反向/左侧 lane 的 forward 未随采样顺序翻转）。
   → 模拟侧 `LaneTable.Advance` 按 `s` 前进而 forward 反向，占用区间投影会落到车身后方，安全提交失效。
2. **successor 链路几何断裂**：`links=4085 mismatched(>1m)=1166 maxEndToStartGap=593.38 m`；最差 `2992(len=148) -> 2986(Road) gap=593.38 m`、`3042→3072 590.37`、`2986→3052 553.08`；近距离样本 `3160→1672 53.26 m`、`3190→3160 127.00 m`、`3229→927 121.26 m`。

修复后（同一 bake 版本号 1421707588 的复检）：`reversedForwardLanes=0`、`chain mismatched=0`、`maxEndToStartGap=0.02 m`；但 N=1000 长跑**仍有 1 处**重叠（同 `minGap=-2.511 m`，hash 三 worker 全等）。

### 阶段 D：version=229784018 —— 路口内部 connector 的 JunctionId 补齐

- 诊断：`connectorLanes=1861`，修复前 `junctionInteriorConnectorsWithoutId=1295 junctionsWithUnmarkedInteriorSegments=270/308`（只有入口那一段有 id，路口内部的贯通段没有 → 整路口互斥只覆盖入口，车头进入内部后互斥即被释放，与"车尾清空才释放"语义不符，也解释了残余重叠）。
- 修复后：**`junctionInteriorConnectorsWithoutId=0`、`junctionsWithUnmarkedInteriorSegments=0`**，`connectorWithJunctionId=1828`（bench 口径：**enabled** connector，全量 connector 1861）。
- **口径对齐**（与 lane-graph 核对）：`ConnectorLanes - ConnectorWithJunctionId = 33` 里有 24 条是 `AiForbidden` connector，真正"沿 connector 链不可达任何带 id 入口"的孤立段只有 **9 条**（lane-graph 口径 `connectorsWithoutJunction=9`）。二者差异只是是否计入 `AiForbidden`，不影响门禁；bench 打印字段的注释已写明该口径。
- **语义边界**：JunctionId 粒度是"出发端口节点"（同一 prefab placement 的不同端口各有 id，如 origin 6564 的 280/281）；130 条内部段被多个入口 id 共享时按确定性先到先得归属（`ambiguousInteriorJunctions=130`）。若 P4 桥接阶段观察到**不同入口方向之间**在路口内部发生重叠，最直接的加固是改成一 placement 一个 footprint id（歧义归零、互斥更粗、吞吐更低）——该改动属图语义，需 Lead 批准后由 lane-graph 切换。
- 该版本 raw 矩阵 `audit=0`（N=1000 也归零）→ 四门禁全 PASS。

**另外修了一处模拟侧 bug（`src/core/traffic/simulation/LaneTable.cs`）**：`BuildSuccessors` 过去只过滤 `id<0 || id>=n || id==i`，没有过滤 `!LaneUsable[id]`，AI 可能驶入 `AiForbidden` lane 并占用其几何（这正是 cleaned 变体 30 条 `reason=K` 链接的来源）。现改为同时剔除不可用后继（此类 lane 对 AI 成为 sink 并被回收），本图本 seed 下 hash 未变（无行为回归），Smoke `--traffic-sim-tests` 仍 94/94 PASS。

---

## 5. 最终 raw 矩阵（version=229784018）

`--realmabench --vehicles 200,500,1000 --workers 1,2,4 --ticks 36000 --warmup 300`，respawn 开，seed `0x5EED1234`。产物 `bench-output/real-map-bench.csv|.json`。

### 5.1 tick 性能

| N | w | p50 | p95 | p99 | max | alloc B/tick | 阶段 p95：decisions / commit / occupancy |
|---|---|-----|-----|-----|-----|--------------|------------------------------------------|
| 200 | 1 | 0.038 | 0.112 | 0.181 | 3.272 | 0 | 0.020 / 0.029 / 0.020 |
| 200 | 2 | 0.039 | 0.063 | 0.077 | 2.872 | 0 | 0.010 / 0.021 / 0.014 |
| 200 | 4 | 0.039 | 0.064 | 0.075 | 0.385 | 0 | 0.010 / 0.022 / 0.014 |
| 500 | 1 | 0.077 | 0.127 | 0.150 | 0.366 | 0 | 0.027 / 0.034 / 0.019 |
| 500 | 2 | 0.089 | 0.128 | 0.153 | 3.058 | 1560 | 0.029 / 0.034 / 0.019 |
| 500 | 4 | 0.090 | **0.131** | 0.162 | 2.048 | 1983 | 0.031 / 0.035 / 0.020 |
| 1000 | 1 | 0.158 | 0.236 | 0.268 | 2.481 | 0 | 0.061 / 0.052 / 0.030 |
| 1000 | 2 | 0.170 | 0.222 | 0.260 | 0.977 | 1561 | 0.049 / 0.052 / 0.030 |
| 1000 | 4 | 0.161 | 0.224 | 0.260 | 0.935 | 1995 | 0.050 / 0.053 / 0.030 |

（单位 ms；max 列的单 tick 尖峰来自 GC/调度抖动，p99 均 <0.27 ms。）

### 5.2 交通质量与路口

`--realmabench` 默认即**冲突感知路口仲裁**（`WholeJunctionMutex=false`，A/B 见 §5.4）。

| N | stopped% | mean speed | speed p50 / p90 | gap p10 / p50 / p90 (m) | grants / denials | heldMax | holdersMax | concurrentGrants | conflictDenials | exitDenials |
|---|---------|-----------|-----------------|--------------------------|------------------|---------|-----------|------------------|-----------------|-------------|
| 200 | **0.0%** | 13.25 | 13.67 / 13.70 | 77.79 / 165.79 / 180.66 | 255 691 / 74 843 | 46 | 53 | 39 609 | 66 429 | 6 740 |
| 500 | **7.4%** | 7.91 | 11.55 / 13.70 | 2.08 / 2.69 / 4.64 | 491 905 / 890 322 | 85 | 106 | 118 978 | 785 066 | 94 829 |
| 1000 | **21.7%** | 6.03 | 0.90 / 13.70 | 2.00 / 2.51 / 3.45 | 759 297 / 2 843 617 | 143 | 190 | 239 918 | 2 284 854 | 312 770 |

`maxStalled=0`（没有任何 1 秒以上的全城停摆）；active 曲线 20 分钟内恒定（200/500/1000），无泄漏。
三行 `busyDenials=0`（每路口 8 holder 上限从未打满）：denial 由**真实轨迹冲突**（conflict）与**出口容量**（exit）构成，不再是"整路口被占"。

停驶构成（采样 tick 的活跃车占比）：N=200 `holder 0.0% / waitingPermit 0.6% / downstreamQueue 0.0%`；N=500 `0.1% / 2.7% / 5.0%`；N=1000 `0.1% / 4.6% / 9.3%`。**等许可只占小头，主要停驶来自下游排队/跟车**（密度 + 默认后继路由），见 §9。

### 5.3 确定性

同 seed、同输入下 workers=1/2/4 的 `ComputeStateHash` 逐 N 全等：

| N | hash（冲突感知仲裁） |
|---|------|
| 200 | `7CF1FC15763198B6` |
| 500 | `59976941B6CA0E79` |
| 1000 | `49462919E5778927` |

旧整路口互斥的 hash（`0C17B8D79FCE9375` / `0339519314527B69` / `8E15FCFCE63692BD`）不同是预期的（许可顺序变了），但两种模式内部 1/2/4 workers 都逐位一致。

分配：顺序路径（含 1000 辆）**0.0 B/tick**；并行路径 1.56–1.99 KB/tick，全部来自 BCL `Parallel.For` 调度（模拟自身 0）。

### 5.4 路口仲裁 A/B（task-16：无信号路口无故停车）

烘焙图**没有信号相位数据**（`lightTime` 语义未取证，`Signals` 输入为空）。旧 `JunctionArbiter` 是整路口单 holder 互斥，于是每个路口都等价于 all-way stop。A/B 三档（20 分钟、N=200/500/1000、w=1 的交通质量 + w=4 的 p95）：

| 配置 | stopped% | mean speed | denials | 其中 conflict / busy / exit | p95 w4 |
|---|---|---|---|---|---|
| 整路口互斥（`--mutex-junction`，修前） | 15.5 / 34.4 / 49.4% | 10.68 / 6.15 / 3.86 | 500 276 / 2 988 478 / 9 798 446 | 0 / 499 414 / 2932 268 / 9 657 595 total busy | 0.075 / 0.129 / 0.229 |
| 多 holder + 旧宽度判据（`--conflict-lanewidth`，WIP `4c99fa6` 口径） | 15.5 / 30.2 / 44.8% | 10.65 / 6.71 / 4.33 | 474 165 / 2 373 546 / 7 213 951 | 451 667 / 2 095 598 / 6 461 470 conflict | 0.075 / 0.128 / 0.232 |
| **多 holder + 净距 2.0 m（默认，最终）** | **0.0 / 7.4 / 21.7%** | **13.25 / 7.91 / 6.03** | **74 843 / 890 322 / 2 843 617** | 66 429 / 785 066 / 2 284 854 conflict | 0.064 / 0.131 / 0.224 |

三档 overlap 均 0、跨 worker hash 均一致、build+SoA 均 <200 ms，p95 不退化。

**冲突矩阵是否过保守**（关键修正）：

| 判据 | 冲突对 / 非冲突对 | 冲突比例 | 全冲突路口 | 可并发路口 | 最大冲突度 | build |
|---|---|---|---|---|---|---|
| 旧：`(w_i+w_j)/2*0.9`（3.5 m 车道 ≈3.15 m + 0.5 余量） | 4 884 / 2 148 | **69.5%** | 127 / 308 | 165 | 13 | ~17 ms |
| 新：固定净距 2.0 m（≈1.9 m 车身宽）+ 0.5 m 余量 | 2 420 / 4 612 | **34.4%** | 120 / 308 | 172 | 8 | ~27 ms |

- 旧判据把同 prefab 内大量平行但可并行的 connector 判成冲突 → 退化回近似单 holder（`4c99fa6` 只把 stopped% 从 36.2 降到 30.2 就是这个原因）。
- 冲突表规模：308 个路口 / 1852 个入口运动 / 每路口最多 16 条 lane，7032 对运动；构建 17–33 ms（计入 build+SoA 门禁仍只有 180 ms）。
- **净距 1.0 / 1.5 / 2.0 m 三档产生完全相同的冲突表**（2418 vs 2420 对），说明该图上不存在 1–2 m 的"擦边"轨迹；取 2.0 m 既不保守也不放水，且给车身宽（1.9 m）留了余量。
- `JunctionMaxHolders=8` 从未打满（`busyDenials=0`）；单路口实际并发峰值由真实几何决定（全图 holdersMax 53–190）。

---

## 6. cleaned 子图 A/B（上界对照）

`--cleaned-graph`：keep = 非 `AiForbidden` 且非反向 forward；successor 只保留 `_keep[next]` 且端到端 gap ≤1 m 的链接。
最终版本实测：`keptLanes=4037 droppedLanes=1742 prunedLinks=30`（30 条全部 `reason=K`，即指向 forbidden lane，已被 §4 的 `LaneTable` 后继过滤覆盖）→ **cleaned 与 raw 行为完全等价**（冲突感知仲裁下 hash 逐 N 与 raw 相同，见 §5.3）。

| N | w | raw p95 | cleaned p95 | raw max | cleaned max | audit |
|---|---|---------|-------------|---------|-------------|-------|
| 200 | 1 | 0.112 | 0.096 | 3.272 | 3.334 | 0 |
| 200 | 4 | 0.064 | 0.062 | 0.385 | 0.468 | 0 |
| 500 | 1 | 0.127 | 0.128 | 0.366 | 2.809 | 0 |
| 500 | 4 | 0.131 | 0.132 | 2.048 | 1.555 | 0 |
| 1000 | 1 | 0.236 | 0.240 | 2.481 | 4.776 | 0 |
| 1000 | 4 | 0.224 | 0.230 | 0.935 | 1.283 | 0 |

产物 `bench-output/real-map-bench-clean.csv|.json`。结论：clean 视图与 raw 已无行为差异（那 30 条链接对 AI 不可达，后继过滤已覆盖），两者 stopped%/hash 完全一致；raw 是主口径。

---

## 7. churn 稳定性（500 辆，每秒 20 次 despawn+respawn）

产物 `bench-output/churn-raw500.csv|.json`；`churn=24000` 次请求、`retired=respawned=24063`、`respawnRejected=750`（候选点间距不足，自动换候选）。

| w | p50 | p95 | p99 | max | alloc | audit | hash |
|---|-----|-----|-----|-----|-------|-------|------|
| 1 | 0.077 | 0.144 | 0.338 | 3.279 | 0 | 0 | `87771AC6BBA9331C` |
| 4 | 0.094 | 0.133 | 0.159 | 0.583 | 1979 | 0 | `87771AC6BBA9331C` |

stopped **1.0%**、mean 11.51 m/s、minGap 6.295 m、audit 0。churn 下路况反而更通畅——随机重生成把密度摊开了；这说明 §5.2 的 stopped% 来自**固定高密度下的排队**，不是回收/生成路径的稳定性问题。

---

## 8. 门禁判定

`TrafficBench real-map PASS`，退出码 0。

| 门禁 | 阈值 | 实测 | 结论 |
|------|------|------|------|
| build + SoA 物化 | < 3000 ms | build 131.7 ms + SoA 48.6 ms = **180.3 ms** | PASS（16× 余量） |
| N=500 workers=4 core tick p95 | ≤ 2.0 ms | **0.131 ms**（p99 0.162） | PASS（15× 余量） |
| 车身重叠 | 0 | 9 行全 0（minGap 均 2.000 m） | PASS |
| 跨 workers 状态哈希 | 逐 N 相同 | 3 组全等 | PASS |

阈值未做任何调整。

---

## 9. 吞吐分析：冲突细分之后还剩什么

tick 性能有 15× 余量，问题完全是**语义/密度**。冲突感知仲裁已经把"路口无故停车"消掉（§5.4），剩下的 stopped% 构成（§5.2）：

1. **下游排队/跟车是主项**：N=1000 时 `downstreamQueue 9.3%`、`waitingPermit 4.6%`、`holder 0.1%`；N=500 时 `5.0% / 2.7% / 0.1%`。也就是说继续细分路口冲突最多只能碰到 2.7–4.6% 这块，且还要冒安全风险；**真正的大头是下游队列**——密度 + 默认后继路由导致车流集中。
2. **出口容量是许可拒绝的第二大来源**：`exitDenials` N=500 94 829、N=1000 312 770（占 denial 的 11%），即出口车道排队回流到路口，`FreeDistanceAhead ≥ 车长 + 2 m` 不满足时正确地不让车进路口（防 block-the-box）。这是**应有行为**，不是缺陷。
3. **没有 TrafficDirector**：车辆一律走 `LaneTable.ChooseSuccessor` 的默认后继（最低 id / 道路延续优先），不按目的地分配转向，某些路口/路段流量显著高于平均，形成局部排队。
4. **密度**：1000 辆 / 2031 条 spawnable lane = 0.49 辆/lane；按 slot 容量（28 078 个 8 m 车位）只有 3.6%，瓶颈是路口与下游 lane 的排队长度，而不是 lane 容量。

**是否值得继续细分？结论：不值得（在现有数据和目标下）**。
- 已实现"冲突才让行"：`busyDenials=0`（8 holder 上限从未打满）、`concurrentGrants` 39 609/118 978/239 918 次并发授予；
- 剩余 `waitingPermit` 只占 0.6–4.6%，且其中一部分是出口容量（正确拒绝）；
- 再细分的下一档（时间相位/车道级通行权）需要有信号相位或转向需求数据，当前烘焙图没有，收益 <5% 且安全边界更难证明。

改进方向（P4/P6，未在本任务实施）：
- TrafficDirector 按目的地分配转向，均衡各路口流量（预期直接吃掉 downstreamQueue 大头）；
- 生成配额纳入"路口上游队列长度"（接近饱和的路口上游不再生成）；
- 有真实信号数据后按相位+冲突矩阵联合判定。

---

## 10. spawn 配额建议（给 P4 TrafficDirector / P6 生成器）

基于实测（2031 条 spawnable lane、3649 条最大分量 enabled lane、346 个 200 m 空间网格、最大网格 24 条 lane）：

| 参数 | 建议 | 依据 |
|------|------|------|
| 每 lane 同时车辆 | ≤ 1（短 lane <30 m 不生成） | 本基准即按此配置，N=500 时 stopped 7.4%（冲突感知仲裁） |
| 活跃车辆总数 | ≤ 500（默认）；500–1000 仅在广域/郊区场景 | 500 辆 stopped 7.4%，1000 辆 21.7%（均为冲突感知仲裁） |
| 每 200 m 网格车辆 | ≤ 8 | 网格最多 24 条 lane，按 1 辆/3 条 lane 计；实测密度集中区排队最重 |
| 生成点最小间距 | 纵向 ≥ 6.5 m（车长+minGap）、横向 ≥ 2.4 m | `RealMapPlan.MinLongitudinalSeparation / MinLateralSeparation` |
| 玩家视野内 | 不生成（`AllowVisible=false`），`ViewDistance` 由桥接层给 | 现有 `Spawn` 语义 |
| 组件选择 | 只用最大连通分量（覆盖 91% spawnable lane，202 条在分量外） | 分量外 lane 无法回流主干，容易变成死胡同积水 |
| respawn 前检查 | 必须做世界坐标间距检查（`SkipGapCheck=false` + OBB 间距） | 本基准 `respawnRejected` 3/5/727，说明不做检查会生出重叠 |

---

## 11. 已知缺口

1. **剩余 stopped% 主要是下游排队**（§9），不是路口许可；再细分的收益 <5%，不建议在没有信号/转向数据的情况下继续。粒度更细的车道级通行权留待有相位数据后做。
2. **9 条孤立 connector**（沿 connector 链不可达任何带 id 的入口；另有 24 条 `AiForbidden` connector 也无 id）不在任何路口内部链路上，对 AI 表现为普通 connector，不影响门禁与重叠。
3. **JunctionId 粒度是"出发端口节点"**，130 条路口内部段被多个入口 id 共享（确定性先到先得）。若 P4 桥接发现不同入口方向在内部重叠，可改成一 placement 一个 footprint id（需 Lead 批准，属图语义）。
4. **单 tick 尖峰**：max 偶见 2–3 ms（偶发 GC/线程池唤醒），p99 <0.27 ms；不影响 30 Hz 预算。
5. **换道未实现**（P3 明确 N/A）：所有车辆固定 lane，`WheelAngleRad` 恒 0。
6. **玩家/事故 OBB 障碍未进真实图基准**：真实图基准聚焦车辆流与路口；玩家阻挡/接管由 P2 合成图用例覆盖（`--traffic-sim-tests` 109/109）。
7. **路由**：`SetIntent` 存在但本基准未使用（默认后继路由），真实"按目的地路由"属 TrafficDirector。
8. **初始生成可能落在路口 lane 内**：bench 的 `--avoid-junction-spawns` 可跳过路口 lane（N=500 实测 stopped 7.4%→5.2%），但会略微增加"停在路口前"的超调车（unknownDenials 上升）；P4 Director 的生成车道表已排除 `LaneJunction >= 0` 的 lane（见 `ai-traffic-p4-director-policy.md`）。

---

## 12. 复现与产物

| 产物 | 内容 |
|------|------|
| `bench-output/real-map-bench.csv` / `.json` | 最终 raw 矩阵 9 行 + plan/gates 全字段（41 列 CSV；JSON 含曲线、图 plan 诊断） |
| `bench-output/real-map-bench-clean.csv` / `.json` | cleaned 子图 A/B（6 行） |
| `bench-output/churn-raw500.csv` / `.json` | churn 稳定性（2 行） |
| `bench-output/real-map-provisional.csv` / `.json` | 阶段 A 修前基线（JunctionId 全 -1，stopped 90%+），保留作对照 |
| `bench-output/traffic-bench.csv` / `.json` | P3 合成图矩阵（见 `docs/ai-traffic-p3-parallel.md`） |

`bench-output/` 已在 `.gitignore` 中，复跑即可重建。

---

## 13. 代码清单（本任务新增/修改）

全部在 `tools/BusDriver.TrafficBench/`（写域内），另加一行只读诊断 API：

| 文件 | 说明 |
|------|------|
| `RealMapBench.cs` | 真实图基准主程序：加载、plan、矩阵、采样、门禁、CSV/JSON、`--inspect`、重叠诊断、churn、停摆探针 |
| `RealMapPlan.cs` | 最大分量/spawnable lane/slot 计算、batch 生成、respawn 候选、间距过滤、重复几何检测、链连续性与采样朝向审计、路口覆盖审计、spawn 空间分布统计 |
| `CleanedGraphSource.cs` | cleaned 子图 adapter（过滤 forbidden/反向 lane，裁剪 gap>1m 链接，记录 `PrunedSamples`） |
| `Program.cs` | 增加 `--realmabench` / `--real-map-bench` 分派（1 行） |
| `src/core/traffic/simulation/TrafficWorld.cs` | 仅新增只读重载 `AuditOverlaps(out float minGap, List<float>? gapSamples)` |
| `src/core/traffic/simulation/LaneTable.cs` | 修 bug：`BuildSuccessors` 剔除 `!LaneUsable` 后继（AI 不得驶入 forbidden lane） |

未改动 `src/core/traffic/graph/`（图语义归 lane-graph）；未改动 design doc / impl-plan；未 git commit。
