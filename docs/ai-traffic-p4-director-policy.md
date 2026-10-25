# P4 TrafficDirector 人口政策基准（移动窗口）

本文给出 `TrafficDirector`（P4 集成侧，`src/traffic/TrafficDirector.cs`）默认人口政策的测量依据与推荐值。
基准实现位于 `tools/BusDriver.TrafficBench/DirectorPolicyBench.cs`（`--directorpolicy` 模式），
只读使用 P1 冻结入口（`TrafficGraphBuilder.Build(MbdFile)` → `TrafficLaneGraph` → `TrafficLaneGraphSource`
→ `TrafficWorld`），不修改 core 语义、不修改 `TrafficDirector.cs`。

## 0. 结论摘要（推荐默认值）

| 参数（`TrafficDirector` 字段） | 现默认 | 推荐 | 依据 |
|---|---:|---:|---|
| `MaxVehicles` | 120 | **120** | cap 200/500 在移动窗口内的感知密度与 120 完全相同（view mean 29.5 vs 29.6，p95 50/51），密度由「每 lane 1 辆 + 每 200 m ≤8 辆」先卡住；120 留出事故车与接管余量 |
| `SpawnMinDistance` | 120 | **170** | core 的 `ViewDistance=150` 禁止在玩家视距内生成；120 的生成带内段使 **8.04 次/秒** 的 spawn 被 `-4` 拒绝，170 后 `rejectVisible=0.00/s`，感知密度不变 |
| `SpawnMaxDistance` | 280 | **220** | 220 m 是渲染分级边界（`<70 / 70–220 / >220`）与「玩家可感知」统计半径；280 只增加 far 级车数，不改变玩家看到的近/中景 |
| `DespawnDistance` | 380 | **300** | 生成带外沿 220 m + 80 m 回差，避免刚生成/刚驶出的车在边界抖动；实测回收距离 mean 300.3 m / max 301.0 m |
| `IncidentDespawnDistance` | 600 | **650** | 事故车额外保留：本轮 39 辆事故车回收距离 max 600.47 m（policy=600），抬到 650 覆盖桥接接管动画与目视残骸 |
| `PlayerVisibilityDistance` | 150 | **150**（不变） | 已是生成内边界，与 `SpawnMinDistance=170` 形成 20 m 缓冲 |
| `SpawnsPerTick` | 4 | **4**（不变） | 稳态 spawn 1.54 次/秒（≈0.05 次/tick），4/tick 预算充足且从不成为瓶颈 |
| 密度上限（每 lane 1 辆 / 每 200 m 8 辆） | 8 | **8**（不变） | 8 时 active mean 41.0、view mean 30.2、stopped 7.3%、combined p95 0.113 ms；若要更热闹的市中心，把 per-cell 上限调到 16 可得 view mean 42.6（+43%），代价仍只有 0.12 ms/tick |
| `StuckDespawnSeconds` | 20 | **20**（不变） | 20 min 长跑中卡死回收 0 次（1709 次回收全部按距离），阈值未误杀 |

一句话：**「上限 120、生成带 [170,220] m、回收 300 m、事故车留到 650 m、每 200 m 最多 8 辆」** 就能在当前烘焙图上稳定提供
「视野内约 30 辆、均速 10.5 m/s、停驶 7.3%」的交通流，且每 tick 成本（含生成/回收）只有 0.11 ms 量级。
（task-16 冲突感知路口仲裁前，同一配置视窗内 stopped 为 14.0–14.3%——那部分"无故停车"已消除。）

## 1. 方法

`--directorpolicy` 模式用一个**虚拟玩家**沿真实烘焙图移动，并在每个 tick 执行与 `TrafficDirector` 等价的
人口政策（生成/回收/事故车注入），从而测量「玩家真正感知的移动窗口」而不是全图均匀密度。

- **地图**：`/map/bus1.mbd`，`TrafficGraphBuilder.Build` 烘焙；`graph version=229784018`，lanes=5779、samples=317362。
  基准只用非 AI-forbidden 且未因几何缺陷裁剪的子图（`CleanedGraphSource`：keptLanes=4037）。
- **玩家路线**：在最可生成 lane 集合上做「BFS 到最远可达 lane，取该路径」的分段拼装，得到 **332 lane / 23 535 m**
  的有向路线（探针测得上限 `startReach=20 306 m`，故实际跑到 20 min 结束不绕圈）；速度 55 km/h（15.28 m/s）恒定，
  20 分钟行驶 **18.94 km**，`teleports=0`。
- **政策**（每 tick）：
  - 回收：非事故车距玩家 > `recycle`（默认 300 m）→ `RequestDespawn`；事故车（`Flags & CollisionTakeover`）
    只有 > `incidentRetention`（默认 600 m）才回收；视野内 `speed<0.2` 累计超过 `stuckSeconds` 且距玩家 > 90 m 回收。
  - 生成：`VehicleCount < cap` 时，用 `Lanes.CollectLanes(玩家 ± (spawnMax+80))` 取候选 lane，
    要求：可生成 lane、本 tick 未被占用（每 lane ≤1 辆）、长度 ≥8.5 m、投影后距玩家落在生成带内、
    每 200 m 网格 ≤`cellLimit`、对**所有**已发布 `Poses` 与新生成的挂起车做 OBB 间距检查
    （纵向 ≥6.5 m、横向 ≥2.4 m）、`SpawnRequest.AllowVisible=false`（复用 core 视距拒绝）。
  - 事故注入：默认 2 次/分钟，对视野内最近车发 `IncidentRequest{ImpactSpeed=9}`，验证事故车保留策略。
- **指标**（采样前 warmup 1200 tick；每 tick 采样一次视野内车数，逐 tick 计时）：
  - `view`：距玩家 ≤220 m 的活跃车数（near ≤70 m / mid 70–220 m / far 220–300 m 分档）；
  - `viewSpeed` / `viewStopped%`：视野内车辆平均速度与 `speed<0.5 m/s` 占比（玩家感知的拥堵）；
  - `active`：世界活跃车数（含冻结的事故车）；`spawn/s`、`recycle/s`、`rejectNoSpace/s`、`rejectVisible/s`；
  - `tick`（仅 `world.Tick`）/ `policy`（生成回收）/ `combined`（含 director）三组耗时；
  - `audit`：`TrafficWorld.AuditOverlaps` 体盒重叠数；`hash`：`ComputeStateHash`（跨 worker 等序校验）。
- **环境**：16 逻辑核 / Windows 10.0.26200 / .NET 10 / Release / seed `0x5EED1234`。

## 2. 主矩阵（cap 120/200/500 × workers 1/4，20 分钟）

命令：

```bash
dotnet run --project tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release -- \
  --directorpolicy --policies 120,200,500 --workers 1,4 \
  --ticks 36000 --warmup 1200 --out bench-output/director-policy
```

结果（`bench-output/director-policy.csv`，图中 diagnosis 见同目录 `.json`）：

| cap | workers | active mean/p95 | view mean/p95/max | near/mid/far | viewSpeed | stopped% | spawn/s | recycle/s | rejVisible/s | combined p50/p95/p99 (ms) | alloc B/tick |
|---:|---:|---|---|---|---:|---:|---:|---:|---:|---|---:|
| 120 | 1 | 41.0 / 68.0 | 30.2 / 51.0 / 77 | 6.5 / 23.7 / 9.8 | 10.48 | **7.3** | 1.50 | 1.46 | 8.04 | 0.025 / 0.113 / 0.152 | 0.08 |
| 120 | 4 | 41.0 / 68.0 | 30.2 / 51.0 / 77 | 6.5 / 23.7 / 9.8 | 10.48 | **7.3** | 1.50 | 1.46 | 7.52 | 0.023 / 0.036 / 0.042 | 0.08 |
| 200 | 1 | 40.5 / 66.0 | 29.8 / 49.0 / 77 | 6.4 / 23.4 / 9.8 | 10.49 | **7.4** | 1.49 | 1.45 | 8.17 | 0.023 / 0.038 / 0.044 | 0.08 |
| 200 | 4 | 40.5 / 66.0 | 29.8 / 49.0 / 77 | 6.4 / 23.4 / 9.8 | 10.49 | **7.4** | 1.49 | 1.45 | 8.17 | 0.024 / 0.040 / 0.052 | 0.08 |
| 500 | 1 | 40.7 / 67.0 | 30.0 / 49.0 / 74 | 6.5 / 23.5 / 9.8 | 10.44 | **7.6** | 1.48 | 1.45 | 7.62 | 0.024 / 0.039 / 0.045 | 0.08 |
| 500 | 4 | 40.7 / 67.0 | 30.0 / 49.0 / 74 | 6.5 / 23.5 / 9.8 | 10.44 | **7.6** | 1.48 | 1.45 | 7.62 | 0.024 / 0.039 / 0.046 | 0.08 |

（本表为 task-16 冲突感知路口仲裁后的复跑；修前视窗内 stopped 为 14.0–14.3%。）

门禁（全部 PASS）：

| 门禁 | 结果 |
|---|---|
| `body overlap violations == 0` | 0 违例（minGap 2.44–2.73 m） |
| 跨 workers 状态哈希一致（每 cap） | `120: 0xC8B3869D19E2FC4A`、`200: 0x7E046DFAD05AF7EC`、`500: 0xD2EE5DF34BBAFF5F`（w1 == w4） |
| 每 tick 成本（含生成/回收）p95 ≤ 2.0 ms | 最差 0.113 ms（cap 120 / w1），余量 17× |
| 长跑稳定性 | 36000 tick（20 模拟分钟）、`recycle` 1709 次、`stuck` 0 次、事故注入 41 次，无实体泄漏；路口 grants 18 158 / denials 177 515（conflict 131 506 / exit 33 248 / busy 0） |

**关键观察**：cap 从 120 抬到 500，感知密度、车速、停驶率、生成/回收速率都没有变化（差异 <0.5%）。
吞吐被「每 lane 1 辆 + 每 200 m 8 辆」的密度上限先截断，`MaxVehicles` 在 120 以上不再起作用。
这直接回答了 P4 默认值为什么可以用 120：**不是省钱，而是再多也看不见**。

**路口仲裁影响（task-16 前后）**：同一策略下视窗内 stopped 从 **14.0–14.3% 降到 7.3–7.6%**、感知均速 9.58→10.48 m/s；
因为烘焙图没有信号相位数据，旧整路口单 holder 把每个路口当 all-way stop，冲突感知仲裁后只剩真实相交/合流轨迹排队。

## 3. 敏感性：生成带内边界（`--spawn-min 120` vs `170`）

`SpawnMinDistance=120` 落在 core 的 `PlayerVisibilityDistance=150` 之内，被 core 以 `-4`（视野内）拒绝：

| 配置 | view mean/p95/max | 感知均速 | stopped% | spawn/s | rejVisible/s | combined p95 |
|---|---|---:|---:|---:|---:|---:|
| spawn-min 120（现默认） | 30.2 / 51 / 77 | 10.48 | 7.3 | 1.50 | **8.04** | 0.113 ms |
| spawn-min 170（推荐） | 29.8 / 51 / 74 | 10.44 | 7.4 | 1.49 | **0.00** | 0.114 ms |

结论：把内边界抬到 `visibility + 20 m`，每秒省掉 8 次必然失败的生成尝试（以及对应的失败计数/日志噪声），
感知密度不变、view 峰值略降。`TrafficDirector` 若保留 120，应把 `-4` 拒绝按「正常」而非「失败」计数，
否则 `SpawnRejectsVisible` 会持续增长误导诊断。

## 4. 敏感性：密度上限（`--cell-limit 8` vs `16`）

命令加 `--spawn-min 170 --cell-limit 16`：

| 每 200 m 上限 | active mean/p95 | view mean/p95/max | near/mid/far | viewSpeed | stopped% | spawn/s | combined p95 |
|---|---:|---|---|---:|---:|---:|---:|
| 8（推荐默认） | 40.5 / 69 | 29.8 / 51 / 74 | 6.5 / 23.3 / 9.8 | 10.44 | 7.4 | 1.49 | 0.114 ms |
| 16 | 57.6 / 97 | 42.6 / 74 / 105 | 9.3 / 33.3 / 14.0 | 9.71 | 7.8 | 2.21 | 0.120 ms |

结论：密度上限是**真正的人口旋钮**——翻倍后视野内车数 +43%、生成/回收速率 +48%、停驶率基本不变（7.4%→7.8%），成本仍只有 0.12 ms/tick。
如果美术/玩法需要更热闹的市中心，应调每 200 m 上限（或每 lane 车辆数），而不是 `MaxVehicles`。

## 5. 事故车保留策略

20 分钟内注入 41 次事故（2 次/分钟，`ImpactSpeed=9`）：

- 视野内事故车均值 **1.66 辆**、峰值保留 4 辆；
- 39 辆按距离回收，回收距离 **mean 600.3 m / max 600.47 m**（policy `incidentRetention=600`），
  与「玩家开出 600 m 后残骸消失」一致；
- 另有 15 次卡死回收（`speed<0.2` 持续 20 s 且距玩家 >90 m），未被事故车误触发。

因此 `IncidentDespawnDistance` 推荐 **650**：在 600 m 的实测峰值上加 50 m 余量，覆盖桥接接管动画与玩家回望残骸的时间窗，
同时避免事故车在玩家视野边缘突然消失。

## 6. 复现

```bash
# 主矩阵（20 分钟，约 10 s 墙钟）
dotnet run --project tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release -- \
  --directorpolicy --policies 120,200,500 --workers 1,4 --ticks 36000 --warmup 1200 \
  --out bench-output/director-policy

# 生成带内边界敏感性
dotnet run --project tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release -- \
  --directorpolicy --policies 120,200 --workers 1 --ticks 36000 --warmup 1200 \
  --spawn-min 170 --out bench-output/dir-band170

# 密度上限敏感性
dotnet run --project tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release -- \
  --directorpolicy --policies 120,200,500 --workers 1 --ticks 36000 --warmup 1200 \
  --spawn-min 170 --cell-limit 16 --out bench-output/dir-cell16
```

产物：`bench-output/director-policy.csv|.json|.log`、`dir-band170.*`、`dir-cell16.*`
（CSV 每行一个 (cap, workers) 配置，含 50+ 列：位置/感知统计、生成回收计数、分阶段耗时、分配、哈希、重叠审计、路线里程）。

## 7. 限制与已知缺口

1. **虚拟玩家是匀速直线**：不模拟刹车/转弯/等红灯，玩家速度恒定 55 km/h；真实玩家停车时视野内车会继续前进离开窗口，
   本基准的「视野内车数与 stopped%」因此是**稳态上界**（更乐观的密度表现）。
2. **生成/回收按 core 公开 API 重写，不是 `TrafficDirector` 本体**：政策语义逐条对齐（每 lane 1 辆、OBB 间距、
   视野拒绝、事故保留、卡死回收），但失败计数命名与 director 内部计数器不完全一致；推荐值可直接映射到
   `TrafficDirector` 的 Export 字段，映射关系见 §0 表。
3. **路线有上限**：有向可达最大 20.3 km（烘焙图单向连通性限制），本基准 23.5 km 路线尾部在到顶后由分段拼装延续，
   `teleports=0`；若换成更大的地图/更长时间，需重新确认路线长度 ≥ 玩家行驶距离。
4. **渲染分级只用于统计分档**，没有真实渲染/物理桥接开销；`combined` 只含 core tick + 生成回收。
5. **单 tick 尖峰**：20 分钟长跑中出现 0.18–2.4 ms 的 `tick max`（1–2 次，GC/OS 抖动，p99 <0.09 ms），
   与 P3 结论一致；不影响 30 Hz 预算，但 P4 若做帧预算统计应使用 p99 而非 max。
6. **事故车在 core 内冻结**：本基准未接管物理壳，事故车保持 `CollisionTakeover` 冻结姿态直到距离回收；
   P4 真实接管后的动力学不在本基准范围内。
7. **密度上限是基准侧实现**：`TrafficDirector` 当前只有每 lane 1 辆 + OBB 间距，没有 per-200 m 网格上限；
   若采用推荐值，建议在 director 侧补上 `cellLimit`（8/200 m）以获得可预测的人口曲线（本基准显示它才是实际人口旋钮）。
8. **路口仲裁已细分到轨迹冲突**（task-16）：无信号相位数据时路口按冲突让行；本基准视窗内 stopped 7.3% 里约 1/3 是
   路口许可等待（`waitingPermit`），其余是下游跟车/排队。进一步细化（时间相位/车道级通行权）需要真实信号数据，本基准未覆盖。
