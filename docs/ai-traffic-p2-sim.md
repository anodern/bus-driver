# AI 交通 P2：顺序模拟核心（`src/core/traffic/simulation/`）

状态：P2 顺序模拟已落地，`--traffic-sim-tests` 67/67 PASS（2026-10-24）。
引擎无关（`src/core/` 不引用 Godot），固定 `dt = 1/30 s`，单线程确定性。

## 1. 文件与职责

| 文件 | 职责 |
|------|------|
| `TrafficMath.cs` | `TrafficVec`（Vec3 无运算符，统一运算/正交化）、`TrafficMath`（IDM、`SafeStopSpeed`、钳制、NaN/0 防护） |
| `TrafficTypes.cs` | `TrafficId`、实体状态/事件/标志枚举、`PoseSnapshot`、`TrafficTickInput/Output`、`SpawnRequest`、`TrafficSimSettings`、`TrafficTickStats` |
| `ITrafficGraphSource.cs` | 只读车道图输入契约：`SourceLane` + 采样 CSR + 后继 CSR |
| `TrafficLaneGraphSource.cs` | 把烘焙图 `BusDriver.Core.traffic.graph.TrafficLaneGraph` 快照成 `ITrafficGraphSource` |
| `SyntheticGraphBuilder.cs` | 测试用图构造器与 `SyntheticGraphs`（Straight/Chain/Ring/CrossJunction/StraightPair） |
| `LaneTable.cs` | 车道列 SoA、采样点 CSR、前后继 CSR、空间网格（64 m）、逆拓扑处理序、`TryGetFrame/TryProject/Advance/Retreat/FreeDistanceAhead` |
| `TrafficRng.cs` | SplitMix64 逐实体 RNG（种子 = worldSeed+id+generation），顺序无关 |
| `VehicleStore.cs` | 车辆 SoA + 实体表（swap-remove）+ id→slot 开放寻址表 + staging 列 |
| `LaneOccupancy.cs` | 每 tick 占用索引：车身跨段区间 + 障碍区间，按 lane 排序 CSR；`FindLeader/FreeDistanceAhead/SpanBlocked/FollowerGap` |
| `ObstacleProjector.cs` | 玩家/事故 OBB → 沿途车道区间（保守放大 + 预测扫掠 + 横向 padding） |
| `JunctionArbiter.cs` | 每路口多 holder 仲裁者：请求登记、确定性排序、**冲突感知并发授权**、逐 holder 车尾清空释放、出口容量校验、红灯 |
| `JunctionConflicts.cs` | 每路口 connector lane 集合 + 运动可达集 + 几何冲突矩阵（中心线最小距离 < 固定净距 2 m 且高差 <1.5 m；共享 lane/出口算冲突；数据不足保守冲突），一次构建、确定性 |
| `TrafficWorld.cs` | 对外唯一入口：`Spawn/Tick/RequestDespawn/SetIntent/TryGetPose/Poses/Events/AuditOverlaps/ComputeStateHash` |
| `jobs/ITrafficJobExecutor.cs` | 区间并行执行器抽象 + `SequentialTrafficJobExecutor`（P3 在此之上加多线程实现） |

测试：`tools/BusDriver.Smoke/TrafficSimulationTests.cs`（M1：IDM/跟车/急停/确定性/生成校验）+ `TrafficSimulationTests.M2.cs`（M2：跨段、红灯、路口冲突表/并发授予/交叉安全/无信号不停车 A/B、出口堵塞、突发障碍、接管锁存、swap-remove 陈旧事件、500 辆 20 min 长跑）。

## 2. 对外 API（P4 桥接以此为准）

```csharp
namespace BusDriver.Core.traffic.simulation;

public sealed class TrafficWorld {
    public TrafficWorld(ITrafficGraphSource source, TrafficSimSettings settings,
                        ITrafficJobExecutor? executor = null);
    public TrafficWorld(TrafficLaneGraph graph, TrafficSimSettings settings,
                        ITrafficJobExecutor? executor = null);           // 烘焙图便捷入口

    public int GraphVersion { get; }        // = 图版本，Tick 输入需匹配
    public int WorldEpoch { get; }
    public int VehicleCount { get; }
    public int PublishEpoch { get; }        // 每次 Tick 成功后 +1
    public ReadOnlySpan<PoseSnapshot> Poses { get; }    // 双缓冲，本 tick 已发布
    public ReadOnlySpan<TrafficEvent> Events { get; }   // 本 tick 事件用完后复用
    public ref readonly TrafficTickStats LastStats { get; }

    public int Spawn(in SpawnRequest request);   // 返回 serialId(>0)，或 -1 容量/-2 车道几何非法/-3 被占/-4 玩家视野内
    public bool RequestDespawn(in TrafficId id); // 下一 tick 生效（A 阶段）
    public bool SetIntent(in TrafficId id, int successorLane);
    public bool TryGetPose(in TrafficId id, out PoseSnapshot pose);
    public bool TryGetId(int serialId, out TrafficId id);
    public TrafficTickOutput Tick(in TrafficTickInput input, float dt);
    public int AuditOverlaps(out float minBodyGap);  // 诊断：重算占用找重叠
    public ulong ComputeStateHash();                 // 确定性/回归指纹
}
```

关键数据结构（`TrafficTypes.cs`）：

- `TrafficId { int Id; int Generation; }`：`Id` 单调递增不复用，`Generation` 防 slot 回收后旧句柄命中新实体。所有跨线程/跨 tick 请求都带 `(Id, Generation)`。
- `TrafficTickInput`：`TickId, GraphVersion, WorldEpoch, PlayerPosition, ViewDistance, Obstacles[], Incidents[], Despawns[], Signals[]`（数组归调用方所有，只读，计数为准；`Create()` 给出空输入，玩家位置在 (0,0,-1e6)）。
- `TrafficTickOutput`：`TickId, PublishEpoch, ActiveVehicles, EventCount, StaleEpoch, Stats`。
- `PoseSnapshot`（impl-plan §2.3 字段）：`Id, Generation, Slot, Position, Forward, Up, Speed, S, LaneId, Flags, WheelAngleRad, Odometer`；`Flags`：0 普通、1 碰撞接管、2 事故体动态、4 待回收。`Position/Forward` 取自车道中心线 + 车头/车尾插值，`S` 为中心点沿车道 s。
- `TrafficEvent`：`Kind, Id, LaneId, S, Data`（`Spawned/Retired/IncidentTakeover/SafetyCorrection/BlockedByObstacle/JunctionGranted/JunctionDenied`）。
- `TrafficTickStats`：`ActiveVehicles, IntegratedVehicles, StaticVehicles, SafetyCorrections, MaxCorrection, EmergencyBrakes, StoppedVehicles, JunctionGrants/Denials/JunctionsHeld, JunctionHolders, JunctionMaxConcurrentHolders, JunctionConcurrentGrants, JunctionConflictDenials, JunctionBusyDenials, JunctionExitDenials, JunctionUnknownOccupantDenials, ObstacleBlocks, ObstacleOverlaps, LeaderSearches, Spawned, Retired, StaleRequests, OverlapViolations, MaxSpeed, MeanSpeed`。
- `TrafficSimSettings`：默认 `Seed=0x5EED1234, MaxVehicles=4096, dt 由调用方传入, DefaultLength 4.5, MaxAccel 1.6, ComfortDecel 1.8, EmergencyDecel 4.0, TimeHeadway 1.2, MinGap 2.0, MaxSpeed 55, LookaheadDistance 80, MaxSuccessorDepth 12, JunctionRequestDistance 30, JunctionExitMargin 2, LateralAccelMax 2.5, SafetyTolerance 0.01, ObstacleLateralPadding 0.25, ObstaclePredictionTicks 3, ViewDistance 600, WheelBase 2.8`；
  路口：`WholeJunctionMutex=false`（true = 旧整路口单 holder，A/B 用）、`JunctionMaxHolders=8`、`JunctionConflictClearance=2`（m）、`JunctionConflictUsesLaneWidths=false`（true = 旧 `(w_i+w_j)/2*0.9` 判据，A/B 用）。

## 3. tick 阶段划分（A–G）

`TrafficWorld.Tick(in TrafficTickInput, float dt)` 严格按序：

- **A 结构提交**（`ApplyStructure`）：事故锁定（`IncidentRequest` 命中 Active → `State=Incident`、`Flags|=CollisionTakeover|DynamicIncident`、速度/加速度清零、退出积分与路口持有、发 `IncidentTakeover` 事件）→ 待回收（API 队列 + `input.Despawns`）→ 统计本 tick 生成数。陈旧 epoch/图版本请求直接拒绝（`StaleEpoch=true`，`StaleRequests++`）。
- **B 占用构建**（`BuildOccupancy`）：把 Active + Incident 车体按跨段区间与障碍投影区间写入 `LaneOccupancy`，每 lane 按车头降序排序。Incident 车体仍占位（阻挡后车），但不再积分。
- **C 意图/请求**（`UpdateIntents`）：刷新 `IntentSuccessor`；接近非路口车道末端 `JunctionRequestDistance` 内、目标后继属于某路口时登记 `CandidateJunction` 与首次请求 tick。
- **D 路口仲裁**（`JunctionArbiter.BeginTick/ReleaseCleared/Arbitrate`）：逐 holder 释放「车尾已离开路口」的持有者（一个 holder 释放不影响同路口其它 holder）；同 tick 对每个路口按「请求 tick 早→Id 小」确定性遍历请求，逐个尝试授予：信号非停 + 出口满足 `FreeDistanceAhead ≥ 车长 + JunctionExitMargin` + 与本路口已有 holder（含本 tick 已授予）的**运动冲突矩阵**均不冲突才授予；每路口并发 holder 上限 `JunctionMaxHolders`。**没有信号相位数据时路口按轨迹冲突让行，不是 all-way stop**；有 `Signals` 输入时该路口仍整路口红灯。`WholeJunctionMutex=true` 回到旧的单 holder 行为（A/B 与回归用）。denial 按原因拆分：conflict / exit / busy / unknown-occupant。运动冲突表见 `JunctionConflicts`：每路口 lane 集合 + 每个入口 lane 的路口内可达集/出口集；两运动若共享可达 lane 或出口（合流）或中心线最近距离 < `JunctionConflictClearance`（默认 2 m，≈ 车身宽）且高差 <1.5 m 则冲突；数据不足保守判冲突。
- **E 决策**（`DecideRange`，经 `ITrafficJobExecutor.Range` 按 slot 区间并行安全）：IDM 跟车（视距 `LookaheadDistance`）+ 视线速度上限 `min(路段限速, 曲率限速 sqrt(aLat/|κ|), 期望速度因子)` + 停止线/路口屏障 `SafeStopSpeed` 限速 + 障碍虚拟前车。只写本 slot 的 `Cand*` 列。
- **F 安全提交**（`CommitCandidates`）：按「候选车头所在车道」分桶，沿逆拓扑序（下游先）逐 lane 处理，桶内按候选车头降序（车头最远先），逐一用 `Advance` 从旧车头推进；推进量受 `_limit`（已接受前车车尾 − minGap，跨后继链传递）与 `_obstacleLimit`（障碍近端 − minGap）双重夹紧。被夹紧即计 `SafetyCorrections`，速度按实际位移重算，**任何情况下不前移**（几何已发生的接触不回退）。
- **G 输出**（`RecycleSink` → `AccumulateStats` → `PublishPoses`）：终点车道车头到 lane 末端且低速 → `Retiring` + `Retired(Sink)` 事件 + swap-remove；随后写另一份 pose 缓冲并交换，`PublishEpoch++`。

## 4. 玩家/外部物理接管通道（P4 依赖）

线程归属：**模拟线程**（P4 = Godot 主线程）。core 内无锁、无 Godot 调用；所有输入经 `TrafficTickInput` 值/只读快照传入。

| 方向 | 接口 | 调用时机 | 语义 |
|------|------|----------|------|
| Godot → core | `input.Obstacles[]`（`ObstacleSnapshot`：OBB 中心/朝向/半长宽高/速度） | 每 tick，主线程投影后 | 只读快照，投影为静止虚拟前车，**只减速/制动**；已发生的接触不回退，计数 `ObstacleBlocks/ObstacleOverlaps` |
| Godot → core | `input.Incidents[]`（`IncidentRequest{Id, ImpactSpeed}`） | 检测到接触/接管时当 tick | **锁存**：命中后实体 `State=Incident`，`Flags|=CollisionTakeover`，永久退出积分，姿态冻结并继续发布；重复请求幂等忽略；陈旧 `(Id,Generation)` 计入 `StaleRequests` 丢弃；**没有解锁 API**，实体只能 `RequestDespawn` 退场 |
| core → Godot | `Poses` + `Events` | `Tick` 返回后、下一 tick 前 | 桥接按 `Id+Generation` 映射节点；`CollisionTakeover` 标志的实体不再由模拟驱动 |
| Godot → core | `Spawn/RequestDespawn/SetIntent/Tick` | 主线程 | 仅主线程调用；`Tick` 内不得并发调用任何 mutating API |

接线顺序（P4 建议）：主线程收集玩家/事故 OBB → 填 `TrafficTickInput` → `Tick` → 读 `Poses` 同步节点 → 读 `Events`（Spawned/Retired/IncidentTakeover）增删节点 → 处理 `IncidentRequest` 的下游接管。

## 5. 测试与结果

命令：
```bash
cd /d/Code/Godot/bus-driver
dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release
dotnet run --project tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release -- --traffic-sim-tests
```
结果：`TrafficSimulationTests PASS: 109/109`，退出码 0。关键数值：

- IDM：自由流 a=1.559、拥堵 a=−12088、静止起步 a=1.600、NaN 输入有限值、`SafeStopSpeed(10 m/s)=6.325`。
- 单车道 3 车 900 tick：重叠 0、稳定速度 23.90 m/s、间距 55.50 m、安全修正 0。
- 硬障碍：停车间距精确 2.00 m，后车排队 6.5 m。
- 跨段：12 m 车同时占用两车道（车尾仍在上一段），后车保持 8.75 m 最小净距、重叠 0。
- 红灯：停在停止线 `frontS=120.00`（lane 末端），授权 0；转绿后授权并通过路口。
- 路口冲突表：`CrossJunction`（4 条 40 m 间距平行 connector）冲突对 0 / 非冲突对 6；`CrossingJunction`（两条垂直 connector 在原点交叉）冲突对 1 / 非冲突对 0；3 m 间距平行双 connector 在净距 2 m 判据下**非冲突**、旧 `(w_i+w_j)/2*0.9≈3.65 m` 判据下判冲突（证明旧判据过保守）。
- 路口并发：4 条平行互不冲突轨迹 600 tick 内并发持有者峰值 **4**、并发授权 198 次、全部车辆通过路口且**最小速度 >2 m/s（不熄火）**，重叠 0。
- 交叉安全：两条垂直轨迹 600 tick 内并发持有者峰值 ≤1、双方均通过、冲突 denial >0，重叠 0。
- 无信号 A/B：同一 4 入口场景，冲突感知模式并发峰值 4、最小速度 >2 m/s；`WholeJunctionMutex=true` 并发峰值 1、最小速度 <0.5 m/s（排队）；两者授权均 ≥4。
- 出口堵塞：出口有静止车 → 授权 0、拒绝 223、停在入口末端；清空后授权 1 并进入。
- 突发障碍（8 m 内出现）：`backwardsTicks=0`、最近间距 2.000 m、安全修正 2 次、停稳后障碍清除 10.46 m/s 恢复。
- 接管锁存：状态 Incident、姿态冻结（frontS 102.250 不变）、`IncidentTakeover` 仅 1 次、120 次重复请求全部幂等忽略；同车道其他车继续行驶。
- swap-remove 陈旧事件：`Retired` 事件携带旧 `Id+Generation`；槽位复用 generation+1；旧句柄事故请求被丢弃（stale=1，无接管），新实体不受影响。
- 500 辆 × 20 min（36 000 tick，`Ring(60,150 m)`）：重叠 0（2 400 次审计，最小净距 9.50 m）、实体数恒 500、无回收泄漏、状态全有限、安全修正 0、最高 9.60 m/s；**1.73 s wall，约 20 749 tick/s**，指纹 `0x7323E30A610926F1`（同 seed/同输入可复现）。

确定性：同图 + 同输入 + 同 seed → 逐 tick 状态一致（`TestDeterminism` 两世界哈希相等 `0x207F01B9BA28DBD9`）；排序键全部显式（车头/Id/请求 tick），不用 Dictionary 遍历序、不共享 RNG、不用 `Parallel.For` 决定写入顺序。

## 6. 实现决定与偏差

1. **路口标定**：烘焙图 `Lane.JunctionId` 直接使用；适配层对 `<0` 归一为 −1。合成图用 `SourcePddNode` 作为 `JunctionId` 提供方。
2. **路口=冲突感知并发（P2 第一版曾是整路口互斥）**：每路口允许多个互不冲突的运动同时持有（上限 `JunctionMaxHolders`，默认 8），各自车尾离开路口后独立释放；冲突判据用 `JunctionConflicts` 的几何/合流矩阵，出口容量在授权时用后继链空闲距离校验。整路口互斥保留为 `WholeJunctionMutex=true`（A/B 与回归）。原因：烘焙图**没有信号相位数据**（`lightTime` 语义未取证、`Signals` 为空），整路口互斥会把每个路口变成 all-way stop；真实图基准 stopped% 从 15.5/36.2/50.6%（N=200/500/1000）降到 0.0/7.4/21.7。
3. **冲突判据用固定净距而不是车道宽**：旧判据 `(w_i+w_j)/2*0.9` 对 3.5 m 车道 ≈3.15 m，会把同 prefab 内大量平行但可并行的 connector 判冲突（真实图冲突对比例 69.5% → 34.4%），退回近似单 holder；现按车身宽取 1–2 m 量级，默认 2 m（≈1.9 m 车身宽），真实图 1.0/1.5/2.0 m 三档产生**完全相同**的冲突表（说明该图上不存在 1–2 m 的"擦边"轨迹），故 2 m 既不保守也不放水。
3. **屏障在 E 阶段限速**：停止线/未授权/终点用 `SafeStopSpeed` 折进决策加速度；F 只负责车-车与障碍的硬夹紧。
4. **占用用 tick 前快照**：F 以旧占用前车车尾为界（新接受车头 ≥ 旧车头 ⇒ 新前车车尾 ≥ 旧车尾），保守且无需两遍。
5. **障碍不反向裁剪**：障碍区间只限制 `candFront` 之前的推进；已与障碍重叠的实体仅停车 + 计数，车头不后退。
6. **生成合法性**：非法车道/几何 → −2，占用/间距不足 → −3，玩家视野内 → −4（`AllowVisible` 可显式放行，供回收/测试）。
7. **回收**：目前只有「终点车道驶出」一种回收（`Retired(Sink)`）；视野外回收与入口再生成由 P4/后续 spawner 决策，不在 P2 内自动做。

## 7. 已知缺口（P2 未覆盖）

- **换道**：`Lane.LeftLane/RightLane` 已进 `LaneTable`，但尚未实现换道决策/申请/横向过渡；现状是「所在车道 + 显式 `SetIntent` 后继」，测试均为固定车道拓扑。
- **方向盘角**：`PoseSnapshot.WheelAngleRad` 目前恒为 0（无横向控制），P4 桥接需要转弯时按曲率先行简化或由表现层补。
- **真实烘焙图通路**：`TrafficLaneGraphSource` + `TrafficWorld(TrafficLaneGraph, ...)` 已编译通过；但 `TrafficLaneGraph` 构造器为 `internal` 且 graph/ 暂无 public builder，headless 测试无法自建真实图，待 lane-graph 提供 builder/`InternalsVisibleTo` 后补一条端到端用例（合成图测试已覆盖同类拓扑语义）。
- **慢决策帧拆分**（5–10 Hz 的路线/换道决策）尚未落地：当前每 tick 全量决策，为 P3 并行留好 `ITrafficJobExecutor.Range` 接缝。
- **曲线限速**用 `MaxAbsCurvature` 静态值，未做逐点曲率。
- **剩余拥堵不在路口许可**：真实图 20 分钟长跑里停驶车辆构成（N=500 → N=1000）为 `waitingPermit 2.7%→4.6%`、`downstreamQueue 5.0%→9.3%`、`holder 0.1%`；进一步细分路口许可最多只能碰到 2.7–4.6% 这块，主要成本是下游排队（密度/默认后继路由导致的车流集中）。真正的改善手段是 TrafficDirector 的路由均衡与生成配额，不是继续细分冲突。
- **无信号路口的车道级通行权**：目前冲突表按「入口运动的整条可达集」判冲突（保守），没有按时间/相位细化；有真实信号数据后应改为相位+冲突矩阵联合判定。

## 8. 复现与门槛

- Smoke 构建 0 error；`Bus Driver.csproj`（Godot 主工程）构建 0 error。
- `--traffic-sim-tests` 退出码 0（P2 门禁：无重叠/无穿线/无实体泄漏/确定性哈希 + 路口/红灯/堵塞/障碍/接管/陈旧事件用例）。
- 500 辆 20 min 长跑 1.73 s（单线程），为 P3 基线。
