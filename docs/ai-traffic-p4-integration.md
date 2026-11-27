# AI 交通 P4 生产集成（task-6）

本文记录 P4「场景集成」的生产实现：**TrafficDirector（生成/回收）+ TrafficRenderPool（渲染分级/插值）
+ 与 task-7 物理桥接（壳/接管）的集成 + MapDriveTest 挂载点 + 无头回归**。
前置工作的契约（区块桥接 API、资产库数据）见 [`ai-traffic-p4-bridge.md`](ai-traffic-p4-bridge.md)，
物理接管细节见 [`ai-traffic-p4-physics.md`](ai-traffic-p4-physics.md)，本层不改这两份文档描述的契约。

- 写域：`src/traffic/TrafficDirector.cs`、`src/traffic/TrafficRenderPool.cs`、`src/traffic/dev/P4/Director/`、
  `src/traffic/dev/Map/`、`scenes/dev/TrafficIntegrationTest.tscn`、`scenes/dev/MapDriveTest.tscn`（仅加一个挂载节点）、
  本文。`src/core/**`、`src/vehicle/**`、`WorldChunkManager*`、`TrafficPhysicsBridge/Shell` 均未改动。
- 未投入代码的新增依赖：`WorldPhysicsLayers.Traffic = 16`（lead 已加）、玩家 mask 已追加 `Traffic`（lead 已改）。

## 1. 交付物

| 文件 | 内容 | 行数 |
|------|------|------|
| `src/traffic/TrafficDirector.cs` | 生产编排：真实车道图烘焙 → `TrafficWorld` 驱动 → 生成/回收 → 壳/接管集成 → 渲染池同步 | 1026 |
| `src/traffic/TrafficRenderPool.cs` | 距离三级 LOD、节点按车款复用、双缓冲插值 + 外推上限、事故车直写、近/中档车轮显隐 | 503 |
| `src/traffic/TrafficWheelVisuals.cs` | 车轮加载：`!desc.sii` 的 `wheel_f`/`wheel_r` → `/vehicle/wheel/<idx>/wheel.pmd`，原型缓存 + `Duplicate` + 可见性/右侧镜像 + 车辆空间→渲染根空间 | 130 |
| `src/traffic/dev/P4/Director/TrafficIntegrationTestScene.cs` | 无头回归（真实图，86 项断言：生成/回收/接管/租约/贴地/朝向/行进方向/车轮/轮位标记/轮辋朝向/车轮滚动/人口） | 1391 |
| `scenes/dev/TrafficIntegrationTest.tscn` | 回归场景入口 | — |
| `src/traffic/dev/Map/TrafficMapAttachment.cs` | MapDriveTest 挂载点（场景默认开启；`BUSDRIVER_TRAFFIC=0` 关，`BUSDRIVER_TRAFFIC_NEAR=1` 近距离调试） | 182 |
| `scenes/dev/MapDriveTest.tscn` | 新增 `TrafficIntegration` 节点（`Enabled=true`，默认带车流；`BUSDRIVER_BENCH=1` 时自动休眠） | — |

## 2. 架构与数据流

```
WorldChunkManager ──ChunkBeforeUnload──┐
                                       ▼
        TrafficDirector ──Tick(30Hz)── TrafficWorld (core/traffic/simulation)
          │        │                     ▲
          │        └── PoseSnapshot[] ───┘（核每 tick 双缓冲发布）
          │
          ├─ TrySpawn / RequestRecycle
          ├─ TrafficRenderPool（节点可视化，距离分级）
          └─ TrafficPhysicsBridge（task-7：60 m 交互域内建壳；ShellLatched → Incident）
```

### 2.1 启用门控

- 场景里放 `TrafficDirector`（或 MapDriveTest 的 `TrafficMapAttachment`），`Enabled = true`。
- 环境变量优先级：`BUSDRIVER_TRAFFIC` 非空时**覆盖**场景里的 `Enabled`（`1`/`true` 开、其它值关）；
  未设置时用场景值——`scenes/dev/MapDriveTest.tscn` 的 `TrafficIntegration.Enabled=true`，即该场景**默认带车流**，
  便于在编辑器里直接调试。`BUSDRIVER_TRAFFIC_MAX` 覆盖 `MaxVehicles`。
- `BUSDRIVER_BENCH=1`（性能基准）时 attachment 自动休眠，保持既有基准口径；要带车流跑基准需显式 `BUSDRIVER_TRAFFIC=1`。
  测试场景程序化构造 Director，不依赖环境变量（`Enabled` 直接设 true）。
- `Initialize()` 失败（数据缺失、图烘焙异常）打印 `TrafficDirector: init failed: ...` 并保持空转，
  **不抛异常**，避免把宿主场景带崩。

### 2.2 初始化

1. 真实图：`GamePaths.MountGameData()` → `new MbdFile(MapPath)` → `RoadDefLoader.EnsureLoaded()` →
   `Cache.PreLoadPrefabDef()` → `TrafficGraphBuilder.Build(mbd).Graph`。实测 bus1.mbd：**lanes=5779、
   samples=317362、≈140–227 ms**（冷启动含数据挂载）。
   合成图（测试/基准）：`SyntheticGraphs.Chain(40 段 × 100 m)`，无地图依赖。
2. `new TrafficWorld(source, settings{ EnableStageTiming=true, ViewDistance=PlayerVisibilityDistance, Seed })`。
3. `TrafficAssetLibrary.LoadAll()`（19 款车，见 bridge 文档）。
4. `BuildSpawnLaneTable()`：只保留 `LaneUsable && !LaneAiForbidden && LaneLength>=40 && LaneSpeedLimit>=3`
   且至少一个前驱/后继的车道，实测 bus1.mbd 可用 **2128** 条。
5. 建子节点 `TrafficRenderPool`、`TrafficPhysicsBridge`（订阅 `ShellLatched`）；
   若已 `SetChunkManager`，订阅 `ChunkBeforeUnload`。

### 2.3 每帧 / 每 tick

`_Process` 按 `TickRate`（默认 30 Hz）累加时间，每帧最多补 6 个 tick（防卡顿后爆炸）。
每个 tick 顺序固定：

1. `FillIncidents()`：`ShellLatched` 收到的接管请求 → 核的 `IncidentRequest[]`（世界坐标系）。
2. `FillDespawns()`：回收队列里的 `TrafficId` 直接下发（**不再用 `_cars` 二次校验**，见 §6 陷阱）。
3. 填 `TrafficTickInput`：`TickId`、`GraphVersion = world.GraphVersion`、`WorldEpoch = world.WorldEpoch`、
   玩家位置、视距、玩家障碍（kind=0）、接管数、回收数。
4. `world.Tick(input, dt)`，`Stopwatch` 记 `LastTickMs`，512 项环形缓冲算 mean/p95。
5. 处理 `world.Events` 的 `Retired` → `ReleaseCar`（释放壳/视觉/租约）。
6. `SyncCars()`（见下）。
7. `TrySpawn()`（见下）。

**契约要点**：`GraphVersion` 必须等于核当前版本，`WorldEpoch` 不允许回退，否则核直接判 stale 并跳过整个 tick
（`StaleRequests++`）。Director 每个 tick 都从 `world` 现读这两个值，因此不会踩到。

### 2.4 生成（TrySpawn）

- 每 tick 最多 `SpawnsPerTick`（默认 4）次尝试，`VehicleCount < MaxVehicles`。
- 可用车道：只取**最大连通分量**里的车道（并查集按 `Succ`/`Pred` 求弱连通；实测
  `component=1922/21`，即 21 个分量里最大一个含 1922 条），避免生成在死胡同小片区。
- 配额（sim-core policy）：`LaneOccupants` 保证**每 lane ≤1 辆**；`CellLimit` 保证**每 200 m 网格 ≤8 辆**；
  另加 OBB 间距检查（纵向 ≥6.5 m / 横向 ≥2.4 m）——两车贴太近时 Jolt 第一帧就会把两个运动学壳判成接触，
  误触"接管"。
- 选点（真实图）：
  1. 玩家在路网上：沿玩家车道最多走 8 段后继链，在链上车道采样点里找落在生成带的点（`TryPickLaneAheadOfPlayer`）；
  2. 玩家不在路网上：用 `SpawnBandCenter`（最后的路网位置，或每 15 tick 以 2000 m 半径找到的最近车道）当参考点，
     生成带放宽到 `OffGraphSpawnBandRadius`（1200 m）；
  3. 都失败则回退为「随机抽 64 条可用车道 + 同上采样」。
     原因：出生点常常离最近的连通道路 100 m 以上（MapDriveTest 出生点 (0,-5.4,0) 实测 `nearestLane=111 m`），
     环带探测点几乎不可能落在车道 35 m 内。
- 候选点验收 `TryAcceptSpawnCandidate`：lane 已占 → `SpawnRejectsLaneOccupied`；间距冲突 → `SpawnRejectsSpacing`；
  网格已满 → `SpawnRejectsCellLimit`。必须在**拾取循环内部**验收，否则同一 lane/同一点会被反复拾取，
  生成预算全花在"被占"上（实测车流会卡在 1 辆）。
- 区块门禁：有 `WorldChunkManager` 时，候选点周围 `8×6×16 m` 必须 `IsCollisionReady`，否则计数 `SpawnRejectsChunk` 并跳过。
- 车款：从 19 款里随机；速度 = `min(asset.Speed, LaneSpeedLimit) * 0.9`；尺寸用 `TrafficModelInfo.BodySize`。
- `SpawnRequest.AllowVisible = false`：核拒绝在玩家视距（`PlayerVisibilityDistance`，默认 150 m）内生成（错误码 -4）；
  `SpawnMinDistance=170 > 150` 后该项应恒为 0（回归断言）。
- 错误码统计：`-1` 容量、`-2` 车道几何非法（`SpawnRejectsNoSpace`）、`-3` 被占（`SpawnRejectsNoSpace`）、
  `-4` 视距内（`SpawnRejectsVisible`）。

### 2.5 回收（RequestRecycle）

触发条件（任一）：

| 条件 | 计数 |
|------|------|
| 距玩家（或离图时的路网锚点）XZ > `DespawnDistance`（默认 300 m） | `DespawnRequests` |
| 所在区块即将卸载（`ChunkBeforeUnload`，256 m 网格归属） | `ChunkUnloadRecycles` |
| 速度 < 0.2 m/s 持续 `StuckDespawnSeconds`（20 s）且已在壳外 | `StuckRecycles` |
| 事故车距玩家 > `IncidentDespawnDistance`（默认 650 m） | `DespawnRequests` |
| 测试/场景切换：`DespawnAllVehicles()` | `DespawnRequests` |

`RequestRecycle` 立即释放壳、渲染节点和事故车租约（视觉立刻消失），并把 `TrafficId` 排进回收队列；
核在下一个 tick 的 `ApplyStructure` 里 `RetireIfPresent` 并 `Emit(Retired)`，Director 的 `ReleaseCar` 兜底。

### 2.6 物理接管集成

- 壳只在玩家 `ShellEnterRadius`（60 m）内创建，离开 `ShellExitRadius`（90 m）且未锁存就释放。
- **三步出生**（p0-collision 的 `TrafficPhysicsBridge` API，commit `1c73cde`）：
  1. `TryResolveSpawnPose(info, desired, out resolved, out reason)`：5 条 raycast 多点地面探测 + 拟合法线，
     按壳盒 8 角最低点落位（`SpawnGroundClearanceMeters=0.04`）；失败则计数 `ShellResolveFailures` 并退回 desired。
  2. `IsSpawnPoseClear(info, resolved, out reason)`：壳盒 shape query（`Road|Terrain|Vehicle|Traffic`）；
     相交则计数 `ShellUnclearRejects` 并**不建壳**（下一 tick 重试）。
  3. `SpawnShell(id, ++car.ShellGeneration, asset, resolved)`。
  用 generation 单调递增 + `TryApplyPoseCommand` 的 generation 校验防止旧命令写进新壳。
- 未锁存：每 tick `TryApplyPoseCommand(id, generation, pose)` 写目标位姿（壳侧 `_IntegrateForces` 写 Transform/速度）；
  下发前先做间距检查，不通过则 `OverlapCommandSkips++` 跳过（避免运动学壳互撞误锁存）。
- `ShellLatched`（Jolt 检测到非地面接触冲量）：Director 标记该车 `Incident`、`TakeoverTotal++`，
  把 `IncidentRequest` 喂给核（核把该车永久移出积分），此后**本层不再下发任何命令**。
- 兜底：若 `TryApplyPoseCommand` 返回 false 且 `IsPhysicsOwned(id)`，同样标记 Incident（防事件未派发）。
- `CommandsAfterLatch` 必须恒为 0（回归断言）。
- 实测量化（集成测试）：`shellSpawn resolve=1 resolveFail=0 unclear=0 ok=1 bridgeSpawned=1`；
  `SpawnedShellCount == ShellSpawnTotal + RecycledShellCount`（拒绝路径不刷新壳）。
- **恢复行驶（B 方案，2026-11-11）**：`Incident` 后若停稳（线速度 <0.5 m/s）、最近 1 s 没被挡、车体近似直立，
  且仍在本车道 12 m 内，Director 会在**运动学壳**上规划前进/倒车机动（混合 A*，支持倒车/三点掉头）把残骸
  开回本车道；到点 `ExitPhysicsOwned` + `TrafficTickInput.Rejoins` 把**同一辆车**交还车道模拟
  （不是回收重生）。翻车、离车道太远或持续被挡则按 45 s / 3 次上限回收。参数、planner、壳/桥接/渲染契约
  与回归见 `docs/ai-traffic-p4-recovery.md`。

### 2.7 事故车区块保留（`AcquirePhysicsRegion`）

事故车不参与车道模拟，若脚下区块被卸载，Jolt 里的刚体会掉进虚空。因此每辆事故车：
`_chunks.AcquirePhysicsRegion($"traffic:incident:{serial}", Aabb(center±16 m))` → 引用计数保留 1 个区块；
车辆回收时 `Dispose()`。诊断：`IncidentLeasesAcquired/Released/ActiveIncidentLeaseCount`、
`WorldChunkManager.RetainedChunkCount/PhysicsRegionLeaseCount`。
实测：玩家离开 1100 m（>UnloadRadius 768 m）后 `retainedChunks=1`（普通区块卸载到 13 个），
回收后 `acquired=1 released=1 retainedChunks=0`。

### 2.8 渲染池

- 档位：< 70 m 真实 mesh（High）、70–220 m 低模（Low）、> 220 m 不渲染（Hidden）。
- 节点按车款复用（空闲栈，`MaxFreePerModel=8`），`created/reused/released` 计数可在 `Describe()` 里看。
- 双缓冲插值：`SyncPose` 记录上一 tick 与当前 tick 的位姿，`_Process` 按 `PoseAge / tickInterval` 做
  Position.Lerp + Quaternion.Slerp，并限制外推 ≤ `MaxExtrapolationSeconds`（0.15 s）。
- 事故车（`ApplyShellTransform`）不做插值：直接用壳的物理变换（视觉跟随 Jolt）。壳盒来自 PMC 车体、
  不含轮子，盒底落地后刚体原点会沉到路面下方一个轮腔；Director 对事故车向下探测地面
  （`TrafficPhysicsBridge.TryProbeWreckGround`）并把地面高度交给渲染池，渲染池按
  `clamp(地面Y − 刚体原点Y, 0, 轮腔)` 把模型抬回轮平面（`TrafficRenderPool.ComputeWreckLift`），
  否则轮胎/车体会陷进地面。翻身/悬空时抬升量为 0，所以不跳位。
- **轮子**：高模（`<name>.pmd`）**只含车身、不含轮子**（最低顶点比原点高一个轮腔，实测 0.12–0.45 m），
  轮子是独立的 `/vehicle/wheel/<idx>/wheel.pmd`，由 `!desc.sii` 的 `wheel_f`/`wheel_r` 指定。
  `TrafficWheelVisuals` 按「轮模型 + 左右」缓存原型、每车 `Duplicate` 4 个（左前/右前/左后/右后）；
  原型本身隐藏，**duplicate 后必须显式 `Visible=true`**（`Duplicate()` 会复制 `Visible`，
  2026-10-25 前这里漏了，导致所有 AI 车实际都没有轮子、但节点计数/测试看起来正常）。
- **轮子内外侧**：共享轮模型的轮辋/外侧面在模型空间朝 **+X**（用 LOD 自带烘进网格的轮子做对照核实：
  从车外应看到轮辋辐条，而不是轮毂/轮轴那半边）。`Wheels` 父节点绕 Y 180° 已把 X 翻一次，所以落在渲染根
  +X 侧（物理右侧、资产表 `Left` 项）的轮子还要自己再转 180°；漏掉会让两侧都把轮轴那半边朝外
  （2026-10-25 用户实测反馈后修正）。集成测试断言每个轮子节点的世界 +X 轴与车外方向点积 >0.9（`wrongFacing=0`）。
- **车轮滚动（纯表现层）**：`_Process` 按"本帧插值位移沿车头方向的分量 s"推进转角 **θ = s / r**（前/后轴
  各自半径），因此倒车/被推着走时方向自动正确、与可见位移严格一致。前进时 θ 在 `Wheels` holder 的局部 +X
  上为正（渲染根 -X = 物理左，对应"轮子顶部朝车头滚"）。**性能**：只在近档轮子可见时计算；每车每帧最多
  2 个四元数（前/后轴）+ 4 次节点旋转赋值、无分配；中/远档（LOD 自带轮子）只多一次 null/Visible 检查；
  低速（<0.1 mm/帧）与瞬移（>1.5 m/帧）不推进；角度 wrap 到 [0, 2π) 防长跑浮点漂移。
  实测 render update p95：加滚动前 0.032–0.034 ms，加滚动后 0.054 ms（强制近档 12 辆车、48 个轮节点同时转），
  约 60 fps 帧预算的 0.1%；`WheelSpinNodeUpdates` 可看每帧实际更新的节点数（中远档为 0）。
- **轮位来自 PMG 内的 wheel locator**（原版游戏自己的标记点，不是推算）：每个轮子是一个**匿名 locator**
  （无 name 块），`rotation=(0.707,0,±0.707,0)`（轮子坐标系）、`position` 即轮心；模型空间车头 -Z，
  转车辆空间时 x/z 取反。19/19 款车都有正好 4 个（`ambulance` 另有 2 个匿名后门标记，rotation=(0,0,1,0)，
  按 rotation 特征过滤）。`TrafficAssetLibrary.ReadWheelMarkerPositions` 提取后写进
  `FrontAxleLeft/Right`、`RearAxleLeft/Right`（`AxlePositionsAreDefaults=false`）；只有 mod 车没有标记点时
  才退回"车长 29% 轴距 + 车宽 82% 轮距"的保守默认值。轮心高度直接用标记点 Y（实测与共享轮模型半径差 <0.015 m），
  共享轮模型原点即轮毂中心（资产测试有断言）。
- 轮子只在**高模（近档）**显示；低模 `lod.pmd` 在 18/19 款车里把轮子烘进了网格（`LowIncludesWheels`，
  由最低顶点是否落到地面判定），中档必须隐藏额外轮子，否则一辆车 8 个轮子。
- 车头朝向：SCS 的 PMD/PMG 模型**车头朝 -Z**，渲染根节点局部 -Z 也是世界前进方向 → `ModelYawDegrees=0`
  （不再额外旋转；旧默认 180° 会让全车队倒着开）。车轮挂点保持资产库的车辆空间坐标（+Z 前、-X 物理右），
  但挂在绕 Y 旋转 180° 的 `Wheels` 节点下，换到渲染根空间。
- 节点按车款空闲栈复用（每款上限 `MaxFreePerModel=8`），mesh 首次进档懒构建
  （`PmgMeshBuilder.BuildWithReport(path, false, out report, 0, false)`）。
- 统计：`ActiveVisualCount/NearCount/MidCount/HiddenCount/Created/Reused/Released/HighMeshBuild/LowMeshBuild/MeshBuildErrors/WheelNodeCount/WheelPrototypeBuildCount/WheelBuildErrors/LastUpdateMs/GetUpdateP95Ms()`。

## 3. 公共 API

### 3.1 TrafficDirector

状态/参考：

| 成员 | 说明 |
|------|------|
| `World` `PhysicsBridge` `RenderPool` `LaneGraph` | 子组件（未初始化时为 null） |
| `Initialized` | 初始化是否成功 |
| `GraphLaneCount` / `GraphSampleCount` / `GraphBuildMs` / `WorldBuildMs` | 图与核的构建数据 |
| `VehicleCount` / `ActiveVehicleCount` / `IncidentCarCount` | 车辆计数 |
| `SpawnedTotal` / `RetiredTotal` / `TakeoverTotal` | 累计生成/回收/接管 |
| `ShellSpawnTotal` / `ShellDespawnTotal` / `CommandsAccepted` / `CommandsAfterLatch` | 壳/命令计数 |
| `SpawnRejectsNoSpace` / `SpawnRejectsVisible` / `SpawnRejectsChunk` | 生成拒绝（-3 / -4 / 区块未就绪） |
| `SpawnRejectsLaneOccupied` / `SpawnRejectsSpacing` / `SpawnRejectsCellLimit` | 配额拒绝（每 lane 1 辆 / 间距 6.5×2.4 m / 每 200 m 8 辆） |
| `SpawnLaneComponentSize` / `SpawnLaneComponentCount` / `LaneOccupantCount` | 车道连通分量与占用 |
| `OverlapCommandSkips` / `PlayerOffGraphTicks` | 壳命令重叠跳过 / 玩家离图 tick 数 |
| `ShellResolveCount` / `ShellResolveFailures` / `ShellUnclearRejects` | 三步出生诊断 |
| `TryGetCarPose(id, out pos, out fwd)` / `TryGetCarLanePose(id, out pos, out fwd, out up, out laneId, out speed)` / `TryGetCarVisualBases(id, out rootBasis, out bodyBasis)` | 取证/断言用访问器 |
| `SpawnPickFails` / `SpawnPickNoLane` / `SpawnPickLaneRejected` / `SpawnPickBandFails` | 选点失败诊断 |
| `DespawnRequests` / `ChunkUnloadRecycles` / `StuckRecycles` | 回收来源计数 |
| `IncidentLeasesAcquired` / `IncidentLeasesReleased` / `ActiveIncidentLeaseCount` | 事故车区块租约 |
| `TickCount` / `LastTickMs` / `GetTickMeanMs()` / `GetTickP95Ms()` | tick 性能 |
| `SpawnEnabled` | 运行中关闭生成（清场/测试） |
| `PlayerPosition` | 当前玩家位置（核输入） |
| `Describe()` | 一行诊断字符串（含所有计数 + bridge/pool 摘要） |

方法：

```csharp
bool Initialize();                                   // _Ready 自动调用；测试可显式调用
void Advance(float dt);                              // 手动推一个 tick（测试用）
void SetPlayer(Node3D player);
void SetCamera(Camera3D camera);
void SetChunkManager(WorldChunkManager manager);     // 可运行中重挂（会重订阅事件）
void FillLiveCarIds(List<int> into);                 // 当前存活车的 serial id
bool TryGetCarInfo(int serialId, out string vehicleName, out bool incident, out bool hasShell);
bool TryGetCarPose(int serialId, out Vector3 position, out Vector3 forward); // 读渲染节点位姿
void DespawnAllVehicles();
void Shutdown();                                     // 解绑事件、释放壳/视觉、置空核
```

静态工具：`BasisFrom(in PoseSnapshot)`、`BasisFrom(Vector3 forward, Vector3 up)`、
`QuaternionToBasis(Quaternion)`（Godot C# 没有 `Basis(Quaternion)` 构造）、`XzDistance(Vector3,Vector3)`。

### 3.2 TrafficRenderPool

`Configure(IReadOnlyList<TrafficModelInfo>)`、`Acquire(serialId, asset, Transform3D)`、`Release(serialId)`、
`Clear()`、`SyncPose(in PoseSnapshot, asset, distanceToPlayer)`、`ApplyShellTransform(serialId, Transform3D)`、
`GetVisualPosition/GetVisualTransform/GetTierIndex`、`TryGetVisualBases(serialId, out rootBasis, out bodyBasis)`、
`Describe()`、计数与 `GetUpdateP95Ms()`。

`TryGetVisualBases` 是朝向断言的入口：`rootBasis` 的 `-Z` 是世界前向，`bodyBasis` 的 **`-Z`** 才是"画出来的车头"
（`ModelYawDegrees=0`，SCS 模型本身 -Z 前）。

### 3.3 TrafficMapAttachment（MapDriveTest / MapTest / RouteDriveTest 挂载点）

- 是否启用由 `ResolveEnabled()` 决定：`BUSDRIVER_TRAFFIC` 非空则用环境变量，否则用场景里的 `Enabled`
  （`scenes/dev/MapDriveTest.tscn`、`scenes/MapTest.tscn` 与 `scenes/dev/RouteDriveTest.tscn` 都设为 `true`，
  即三个场景默认带车流）；`BUSDRIVER_BENCH=1` 时默认休眠。关闭时打印
  `TrafficMapAttachment: dormant (...)` 并 `SetProcess(false)`。
- `[Export] MapPath`（默认空 = Director 的 `/map/bus1.mbd`）：任务场景在装配线路后调用
  `SetMapPath(_route.MapPath)`，车道图跟随任务数据里的地图。当前 42 条任务线路的数据都指向 `bus1`，
  但 `base/map/` 还带 `as`/`c`/`nj` 等其它地图，接口保持数据驱动，换图线路无需改场景。
- 玩家载体：优先 `VehicleController`（MapDriveTest / RouteDriveTest），没有则用**自由相机**当玩家（MapTest 的 FreeDebugCamera 场景，
  车流围绕相机生成/回收、相机飞到哪车流跟到哪）；区块管理器可选——有 `WorldChunkManager` 就接上就绪/保留门控，
  没有就跳过区块门控。打印
  `TrafficMapAttachment: attached (map='...' lanes=... spawnBand=... nearestLane=...m player=vehicle|camera chunks=yes|none)`，
  之后每 2 s 打印 `Describe()`。
- `nearestLane` 是玩家/相机到最近车道的 XZ 距离，用于诊断"为什么这个位置没有 AI 车"；MapDriveTest 默认出生点
  距最近车道 **111 m**（桥面高差），MapTest 的自由相机在原点约 **121 m**，车流在 170–220 m 生成带内，
  所以不移动到路网上时只有少量远景车属于正常现象。
- 调试开关 `DebugCloseSpawns`（或 `BUSDRIVER_TRAFFIC_NEAR=1`）：生成带 40–160 m、视距内不生成放宽到 20 m，
  让车流立即出现在视野里（会在视野内凭空出现，仅调试用）；若此时玩家离最近车道仍 >30 m（如默认出生点 111 m），
  直接把玩家挪到最近车道中心并朝向车道前进方向（打印 `TrafficMapAttachment: snapped player onto lane <id> ...`），
  退出开关后不再移动玩家。
- 诊断日志总会打印一行 `TrafficMapAttachment: nearest lane id=<id> at (x, y, z) distance=<d>m`，
  可直接把该坐标填进 `MapDriveTestScene.SpawnPosition`（或场景里改 `SpawnPosition`）把默认出生点放到路网上。

## 4. 参数与开关

Director 主要 export（默认值 = sim-core `docs/ai-traffic-p4-director-policy.md` 推荐值，见 §4.1）：

| 参数 | 默认 | 说明 |
|------|------|------|
| `Enabled` | true | 是否响应 |
| `MapPath` | `/map/bus1.mbd` | 真实图 |
| `UseSyntheticGraph` | false | 测试/基准用合成直链 |
| `MaxVehicles` | 120 | 生产默认 120（`BUSDRIVER_TRAFFIC_MAX` 可覆盖） |
| `TickRate` | 30 | 核 tick 频率 |
| `SpawnsPerTick` | 4 | 每 tick 最多生成尝试 |
| `SpawnMinDistance` / `SpawnMaxDistance` | 170 / 220 | 生成环带（内沿必须 > `PlayerVisibilityDistance`） |
| `DespawnDistance` | 300 | 常规回收距离（生成带外沿 + 80 m 回差） |
| `CellSizeMeters` / `CellLimit` | 200 / 8 | 密度上限：每个 200 m 网格最多 8 辆 |
| `PlayerVisibilityDistance` | 150 | 核的视距内禁生成（-4） |
| `ShellEnterRadius` / `ShellExitRadius` | 60 / 90 | 交互域（壳）滞回 |
| `IncidentDespawnDistance` | 650 | 事故车回收距离（应 > 区块卸载半径） |
| `OffGraphSpawnBandRadius` | 1200 | 玩家离开车道图时生成带放宽半径 |
| `StuckDespawnSeconds` | 20 | 卡死回收 |
| `Seed` | 20251024 | 生成/选点确定性 |
| `CreatePhysicsShells` | true | 关闭则只跑运动学渲染 |
| `SpawnPlayerObstacle` / `PlayerHalfExtents` | true / (1.3,1.6,6) | AI 为玩家刹车 |
| `PlayerNodePath` / `ChunkManagerPath` | 空 | 空则自动查找（Map/Camera 场景约定） |

RenderPool：`NearDistance=70`、`FarDistance=220`、`MaxFreePerModel=8`、`MaxExtrapolationSeconds=0.15`、
`ModelYawDegrees=180`、`BuildHighDetail/BuildLowDetail=true`、`BuildWheels=true`。

### 4.1 人口政策（sim-core task-14 标定，commit `004afd9`）

`docs/ai-traffic-p4-director-policy.md` + `bench-output/director-policy.csv` 的 20 分钟移动窗口实测结论：

- `MaxVehicles` 120/200/500 感知密度完全一样（视野内 29.5/29.6，p95 50/51）——人口先被「每 lane 1 辆 + 每 200 m 8 辆」截断，
  抬 cap 无效，所以默认 120。
- `SpawnMinDistance=120` 会被核的 `ViewDistance=150` 以 `-4` 拒绝 8.04 次/秒；改 170 后 `rejVisible=0`，密度不变。
- `SpawnMaxDistance=220` 与渲染"近/中"档边界对齐；`DespawnDistance=300` = 220+80 回差（实测回收 distance mean 300.3/max 301.0）。
- `IncidentDespawnDistance=650`（实测事故车回收 max 600.47，留 50 m 余量）。
- `CellLimit` 是真密度旋钮：8→16 时视野内 +44%（29.3→42.5），combined p95 仍 0.142 ms。
- 实测流动：视野内 29.5 辆、均速 9.6 m/s、stopped 14.2%、spawn 1.55/s、recycle 1.5/s；
  成本 `world.Tick`+生成回收 combined p95 = 0.048 ms（4 workers）/0.124–0.153 ms（1 worker），alloc 0.1 B/tick，overlap=0。

环境变量：

| 变量 | 作用 |
|------|------|
| `BUSDRIVER_TRAFFIC` | 覆盖场景开关：`0` 关闭、`1` 开启；未设置时用场景 `Enabled`（MapDriveTest / MapTest / RouteDriveTest 默认开） |
| `BUSDRIVER_TRAFFIC_MAX` | 车辆上限（覆盖 Director 默认 120） |
| `BUSDRIVER_TRAFFIC_NEAR=1` | 调试：生成带 40–160 m、视距内不生成放宽到 20 m，车流立刻出现在视野里 |
| `BUSDRIVER_TRAFFIC_TEST_GRAPH=real\|synthetic` | 集成测试用图（默认 real） |
| `BUSDRIVER_TRAFFIC_TEST_MAX` | 集成测试车数（默认 32） |
| `BUSDRIVER_TRAFFIC_TEST_TIMEOUT` | 集成测试帧预算 |
| `BUSDRIVER_TRAFFIC_GROUND_DEBUG=1` | 逐车打印贴地诊断 |
| `BUSDRIVER_TRAFFIC_CAPTURE` / `BUSDRIVER_TRAFFIC_CAPTURE_CLOSEUP` | AI 车流截图（非 headless） |
| `BUSDRIVER_TRAFFIC_CAPTURE_NEAR=1` | 截图取证：强制近档高模（默认车流在 170–220 m 只显示 LOD），用来拍"高模 + `!desc.sii` 轮子" |
| `BUSDRIVER_BENCH_SIGNALS=1` | 真实图 bench 打开信号周期（配合 `--realmabench`），打印绿灯冲突/出口拒绝与绿灯停止线等待 |
| `BUSDRIVER_TRAFFIC_CAPTURE_SIGNALS=<png>` | 截图取证：相机对准最近的 prefab 红绿灯（非 headless），见 `docs/ai-traffic-p4-signals.md` |
| `BUSDRIVER_ASSET_FOCUS=<n>` / `BUSDRIVER_ASSET_SIDE=1` | TrafficAssetTest 取证：把相机拉近某一辆车（可侧视），检查轮位 |
| `BUSDRIVER_MAP_CAPTURE` / `BUSDRIVER_MAP_CAPTURE_FRAMES` | MapDriveTest 截图（非 headless） |

## 5. 无头回归：`scenes/dev/TrafficIntegrationTest.tscn`

```powershell
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . --headless --fixed-fps 60 scenes/dev/TrafficIntegrationTest.tscn
```

真实图、32 车、含 chunk manager。断言 **93 项**（2026-10-25 加入红绿灯计划/相位/灯杆后从 86 增至 93），覆盖：

1. 真实图烘焙（lanes=5779/samples=317362）、`anchor chunks collision-ready`。
2. 生成：`vehicles > 0`、`spawned >= 1`、渲染视觉数 == 车辆数、所有车位姿有限且在地图内。
3. **人口政策**：视野内车数 > 0（`viewRadius=220 m`）、无壳滞留在交互域外（`stray=0`）、
   `SpawnRejectsVisible == 0`（170 > 150）、拒绝速率 < 500/tick、`SpawnRejectsNoSpace == 0`。
4. **贴地（硬指标）**：每车向下 raycast 到 Road 层，`|poseDy| ≤ 0.35 m`（实测 max 0.016/0.080 m）、
   无车陷入路面（`sunk == 0`）、车身-路面间隙 ≤ 轮半径+0.25 m（轮腔被轮子撑满）。
5. **朝向（硬指标）**：渲染车体的 **-Z**（`-bodyBasis.Z`）vs lane Forward ≤ 8°（实测 0.000–0.044°）；
   再用逐帧"视觉前向 · 实际位移方向"点积断言**不是倒着开**（`minDot ≥ 0.95`，实测 0.9998，样本 1700+）；
   同路段对向车 yaw 差偏离 180° ≤ 20°（实测 0.097–3.884°）；车-车间距 `spacingViolations == 0`。
5b. **车轮（硬指标）**：高模不含轮子 → 近档每车必须有 **4 个来自 `!desc.sii` `wheel_f`/`wheel_r` 的轮子**且
   `Visible=true`；轮底与路面差 ≤ 0.06 m（实测 0.000 m）；左前轮沿行驶方向在左后轮之前（防前后装反）、
   轮距/轴距与**资产库从 PMG wheel locator 解析出的挂点**一致、`defaultAxles=0`（轮位不是兜底推算）、
   每个轮子的世界 **+X** 轴指向车外（`wrongFacing=0`，防轮辋/轮轴那半边朝外）、
   中档 LOD 自带轮子的车**不得**再显示额外轮子（防 8 轮）。
   车流正常生成在 170–220 m（只显示 LOD），所以该断言临时置 `RenderPool.ForceNearTier` 覆盖近档路径后再复位。
5c. **车轮滚动**：近档车在动时，前轴转角增量 = 位移/轮半径（误差 ≤0.3 rad）；方向与前进一致
   （`wrongDirection=0`）；由世界旋转差算出的角速度轴指向渲染根 -X（`wrongAxis=0`，防把旋转轴装反）。
6. 性能：核 tick p95 < 8 ms（实测 0.12–0.17 ms）。
7. 瞬移回收/重生：`retired` 增长、`VehicleCount` 下降、回锚点重新生成、视觉数跟随车辆数。
8. 接管：探针刚体撞壳 → `takeover latched`、`bridge reports shell physics-owned`、
   `CommandsAfterLatch == 0`、旧命令被拒、事故车保留、`writesAfterLatch=0`。
9. **三步出生**：`ShellResolveCount >= 1`（`TryResolveSpawnPose` 生效）、`unclear=0`、
   `SpawnedShellCount == ShellSpawnTotal + RecycledShellCount`（**拒绝不刷新壳**）。
10. 区块保留：`incident car holds a physics-region lease`、玩家离开 1100 m 后 `retainedChunks=1`。
11. 收尾：`all vehicles despawned`、`LiveRigidBodyCount == 0`、`render pool empty`、
    `incident leases all released`、`chunk manager has no leftover retention`。

实测输出（通过，2026-10-25 13:1x，轮位标记 + 轮辋朝外 + 车轮滚动；当时 `checks=86`，红绿灯段加入后现为 93）：

```
TrafficIntegrationTest: laneAlign spawn sampled=29 missingVisual=0
  visualYaw(max=0.040deg) rootYaw(max=0.040deg) motionDot(min=0.9998 samples=1649)
TrafficIntegrationTest: wheels spawn near=12 missing=0 hidden=0 wrongCount=0 offGround=0
  worstBottom=0.000m wrongEnd=0 wrongTrack=0 defaultAxles=0 wrongFacing=0
  spin(sampled=3 wrongDir=0 wrongMag=0 wrongAxis=0 worstError=0.000rad) protos=10 errors=0 nodes=104 spinNodes=8
  ok   LOD cars hide the extra wheels (spawn: midLod=5 doubleWheels=0)
  ok   near cars show 4 loaded wheels (spawn: hidden=0 wrongCount=0 visible=12)
  ok   wheel bottoms touch the road (spawn: offGround=0 worst=0.000m -)
  ok   wheels mounted at the right end/track (spawn: wrongEnd=0 wrongTrack=0)
  ok   wheel positions come from PMG wheel locators (spawn: defaultAssets=0 sampled=12)
  ok   wheel rims face outwards (spawn: wrongFacing=0)
  ok   wheel spin sampled on moving cars (spawn: sampled=3)
  ok   wheel spin follows travel direction and distance (spawn: wrongDirection=0 wrongMagnitude=0 worstError=0.000rad)
  ok   wheel spin axis points to the render-root -X (forward roll) (spawn: wrongAxis=0)
TrafficIntegrationTest: groundFit respawn bodyGap=[0.201,0.373]m wheelNodes=140
TrafficIntegrationTest: wheels respawn near=6 missing=0 hidden=0 wrongCount=0 offGround=0
  worstBottom=0.000m wrongEnd=0 wrongTrack=0 defaultAxles=0 wrongFacing=0
  spin(sampled=3 wrongDir=0 wrongMag=0 wrongAxis=0 worstError=0.000rad) protos=14 errors=0 nodes=140 spinNodes=0
TrafficIntegrationTest PASS checks=86
```

> `missingVisual` 是"该车当前档位是 Hidden（远档不渲染）"，不是失败；贴合/朝向/车轮只统计有视觉节点的车。
> `motionDot` 是逐帧"视觉车头(-Z) · 实际位移方向"的最小点积：修复前该值约为 -1（倒着开），修复后 0.9998。
> `wheelNodes` 是当前挂上的轮子节点总数（每辆近档/低模无轮车 4 个）；`protos` 是共享轮子模型原型数。

截图（非 headless，`artifacts/` 已 gitignore）：

| 文件 | 命令 | 结果 |
|------|------|------|
| `artifacts/traffic-integration-anchor.png` | `BUSDRIVER_TRAFFIC_CAPTURE=.../traffic-integration-anchor.png` + `BUSDRIVER_TRAFFIC_CAPTURE_NEAR=1` + 去掉 `--headless` | `TRAFFIC_CAPTURE error=Ok cars=30 framed=10`；车头朝行驶方向、高模贴地且**四个轮子由 `!desc.sii` 加载** |
| `artifacts/traffic-integration-anchor-closeup.png` | 同上（自动生成 `-closeup.png`） | `TRAFFIC_CAPTURE_CLOSEUP error=Ok cars=32 neighbours=6`；低角度近景可见前脸/格栅朝向行驶方向、前轮在轮拱内 |
| `artifacts/traffic-assets-preview.png` | TrafficAssetTest `BUSDRIVER_CAPTURE=...` + 去掉 `--headless` | 19 款高模并排，**每辆都带 `wheel_f`/`wheel_r` 轮子**（预览与游戏内同一条加载路径）；`BUSDRIVER_ASSET_FOCUS=<n>`/`BUSDRIVER_ASSET_SIDE=1` 可拍单车侧视 |

退出码用 `GetTree().Quit(0/1)`（`System.Environment.Exit` 在 Godot 帧内会触发 CLR 断言，shell 只看到 127）。

## 6. MapDriveTest 集成

`scenes/dev/MapDriveTest.tscn` 只加了一个 `TrafficIntegration` 子节点（脚本 `TrafficMapAttachment.cs`）。

### 6.1 默认行为（不设环境变量）

```
TrafficMapAttachment: dormant (set BUSDRIVER_TRAFFIC=1 to spawn AI traffic)
MapStreamTest PASS
```

既有回归不受影响：`BUSDRIVER_MAP_STREAM_TEST=1` 仍 PASS；8/8 动力学、40 项车辆系统仍 PASS。

### 6.2 实测（`BUSDRIVER_TRAFFIC=1 BUSDRIVER_TRAFFIC_MAX=40`）

短窗口（前 ~10 s，玩家仍在车道图附近）：

```
TrafficMapAttachment: attached (lanes=5779 graphBuild=140.4ms worldBuild=21.3ms maxVehicles=40 nearestLane=111m)
TrafficMapAttachment: director vehicles=9 active=9 incidents=0 spawned=38 retired=29 takeovers=0
  spawnRejects(noSpace=1 visible=2 chunk=439 pick=0 laneOccupied=4 spacing=0 cellLimit=0)
  lanes(component=1922/21 occupants=9 overlapSkips=0 offGraphTicks=120)
  tickMs(mean/p95/last)=0.176/0.283/0.107
  render(active=9 near=0 mid=4 hidden=1 created=23 reused=15 released=29 meshes=h0/l4 errors=0 wheels(nodes=92 protos=16 errors=0) updateMs(p95)=0.018)
```

- 稳态 7–9 辆；`spawned 63 / retired 55`（约 2.6 辆/秒流转），`active` 不漂移，tick mean/p95 ≈ 0.13–0.28 ms，
  渲染池 update p95 ≈ 0.02 ms，**无掉落、无抖动、无重叠**。
- 为什么不是 40 辆：MapDriveTest 的巴士出生点 (0,-5.4,0) 距最近车道 **111 m**（`nearestLane=111m`），且之后沿 +Z
  以 ~60 m/s 驶离车道图覆盖范围（`offGraphTicks` 持续增长）。按政策：
  ① 生成点必须落在「最大连通分量车道」的 170–220 m 带内 → 只剩出生点附近那一小片路网；
  ② 该路网的 chunk 在玩家离开后已卸载 → `IsCollisionReady` 拒绝（`chunk=` 计数）；
  ③ 短车道上的车走到 sink 就被核回收 → 观察到的"高流转低存量"。
  这是"玩家离开路网/世界未加载"时的**合法降级**（车流不穿越未加载世界），不是 bug。
- 结论：MapDriveTest 不适合作为车流密度演示场景（玩家不在路网中）；密度/流动证据看 §5 集成测试
  （锚点固定在真实高速路上）和 sim-core 的 `--directorpolicy` 基准（视野内 29.5 辆）。
- 出生点离车道 111 m 这条限制也解释了**为什么生成算法不能"纯随机撒点"**：随机的 XZ 点大概率在路网外
  （稀疏路网下 `FindNearestLane` 经常返回 -1，实测 `pickDetail(noLane=...)` 是最大失败源），
  必须"沿玩家/锚点车道链的采样点 + 环带过滤 + 最多 64 次回退"才能稳定出生在真路上。

### 6.3 RouteDriveTest 任务场景集成（2026-11-10）

`scenes/dev/RouteDriveTest.tscn` 增加 `TrafficIntegration` 子节点（`Enabled=true`）。任务场景在
`RouteAssembler.LoadRoute` 之后、第一个 `await` 之前调用 `SetUpTraffic()`，把 `RouteDefinition.MapPath`
交给 attachment（`SetMapPath`），因此车道图始终来自任务自己的地图；`BUSDRIVER_TRAFFIC=0` 回到无车流基线，
`BUSDRIVER_TRAFFIC_MAX` 限车数，`BUSDRIVER_TRAFFIC_NEAR=1` 用于近距调试。场景里没有该节点时任务照常运行
（打印 `no TrafficIntegration node`）。

`BUSDRIVER_ROUTE_SELFTEST=1` 的交通段（`CheckTrafficAsync`）：

- 等 attach ≤600 帧；`IsDormant`（`BUSDRIVER_TRAFFIC=0`）时打印 skipped，不算失败；
- 断言 Director 已初始化、`director.MapPath == _route.MapPath`、`GraphLaneCount > 0`、物理桥已建立，
  并打印玩家到最近车道的距离（诊断"任务出生点有没有车流"）；
- 900 帧内等到 `SpawnedTotal > 0`，断言 `VehicleCount > 0`、`PlayerPosition` 与任务巴士一致（≤1 m）。

实测（2026-11-10，schoolbus2，headless）：

```
RouteDriveTest: AI traffic map='/map/bus1.mbd' (scene default; BUSDRIVER_TRAFFIC=0 disables, BUSDRIVER_TRAFFIC_MAX caps vehicles)
TrafficDirector: signals plans=70 junctions=222
TrafficDirector: init graph=5779 lanes samples=317362 build=132.6ms world=45.2ms assets=19 spawnLanes=1865 max=120
TrafficMapAttachment: attached (map='/map/bus1.mbd' lanes=5779 ... nearestLane=23m player=vehicle chunks=yes)
RouteDriveTest self-test traffic: attached after 0 frames map='/map/bus1.mbd' ... signals=70 nearestLane=23.0m
RouteDriveTest self-test traffic: live=8 spawned=8 spawnLanes=1865 ticks=80 player=bus
RouteDriveTest PASS
```

`airport1` 同样 PASS（`nearestLane=55.5m`、`live=8`）；`BUSDRIVER_TRAFFIC=0` 时打印 dormant/skipped 后 PASS。
自检逐站传送会把巴士放到 AI 车旁，物理桥会拒绝该壳并打印
`shell spawn pose not clear ... overlap with XMQ6127`——这是预期的自检噪声，不影响断言。

## 7. 门禁结果

| 门禁 | 命令 | 结果 |
|------|------|------|
| 主工程构建 | `dotnet build "Bus Driver.csproj"` | 0 错误 |
| Smoke 构建 | `dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj` | 0 错误 |
| P4 集成回归 | `--headless --fixed-fps 60 scenes/dev/TrafficIntegrationTest.tscn` | **PASS checks=100**（含"物理推离车道 → 规划 4 段机动 → rejoin → 再行驶"），exit 0 |
| 事故恢复 planner | `dotnet run --project tools/BusDriver.Smoke -- --traffic-recovery-tests` | **PASS 28/28 checks**，exit 0 |
| 事故恢复核心 | `dotnet run --project tools/BusDriver.Smoke -- --traffic-sim-tests` | **PASS 124/124 checks**（含 `TestIncidentRejoin`），exit 0 |
| 任务场景交通（开） | `BUSDRIVER_ROUTE_SELFTEST=1` + `RouteDriveTest.tscn`（schoolbus2） | **PASS**，exit 0（traffic 段：attached 0 帧、lanes=5779、nearestLane=23 m、live=8） |
| 任务场景交通（关） | 同上 + `BUSDRIVER_TRAFFIC=0` | **PASS**，exit 0（dormant + skipped） |
| 任务场景换线 | `BUSDRIVER_ROUTE_SELFTEST_SWITCH=schoolbus3` | **PASS**，exit 0（重载后 attachment 重新 attach，nearestLane=38 m） |
| 任务场景另一条线 | `BUSDRIVER_TRAFFIC=1 BUSDRIVER_ROUTE_MISSION=airport1 BUSDRIVER_ROUTE_SELFTEST=1` | **PASS**，exit 0（nearestLane=55.5 m、live=8） |
| 区块桥接回归 | `scenes/dev/TrafficChunkBridgeTest.tscn` | PASS checks=37，exit 0（task-3 交付，未被本任务破坏） |
| 资产库回归 | `scenes/dev/TrafficAssetTest.tscn` | PASS descriptors=19（轮位 19/19 来自 PMG wheel locator，LOD 自带轮子 18/19），exit 0 |
| 地图流式回归 | `BUSDRIVER_MAP_STREAM_TEST=1` + MapDriveTest | PASS，exit 0 |
| 车辆动力学 | `scenes/dev/VehicleDynamicsTest.tscn` | PASS 8/8 |
| 车辆系统 | `scenes/dev/VehicleSystemsTest.tscn` | PASS (40 checks) |

## 8. 已知限制与缺口

1. **资产覆盖 19 款而非 25 款**：`base/vehicle/ai/` 只有 19 个 `!desc.sii`（`police1` 只有贴图）。设计稿的 "25 款" 与数据不符，见 bridge 文档。
2. **渲染分级只按距离**：没有按"可见性/朝向/后视镜"细分；远档直接隐藏，未合并成 MultiMesh。300 辆同屏的批量渲染预算（设计稿 §9.2：≤1 ms/render frame）尚未验证。
3. **车灯/夜灯/刹车灯**未实现（设计稿 §8.3 要求实例数据驱动）。
4. **事故车保留距离**：默认 `IncidentDespawnDistance=650 m`（policy 值，实测回收 max 600.47 + 50 余量），
   必须大于区块卸载半径（768 m 时该值反而 < 卸载半径，需与流式参数一起调）；集成测试里临时用 3000 m 以区分
   "区块该卸载"与"事故车该保留"。
5. **质量/惯量是项目默认值**（轮位不再是）：`base` 没有质量数据，见 bridge 文档 §2.4；物理壳尺寸优先 PMC 盒并集。
   轮位取 PMG 内的 wheel locator（19/19 款车，见 §2.8），轮半径取共享轮模型实测；只有 mod 车没有标记点时
   才退回"车长 29% / 车宽 82%"的保守默认值（`AxlePositionsAreDefaults=true`）。
6. **没有 2000 车规模压测**：默认 120 车、回归 32 车；sim-core 的 `--directorpolicy` 已给出 500 cap 下
   成本（combined p95 0.05–0.15 ms、alloc 0.1 B/tick），但 2000 车的批量渲染预算（设计稿 §9.2）仍未验证。
7. **玩家与 AI 的碰撞**依赖 lead 已加的玩家 mask `Traffic`；玩家推撞后的"接管"由 task-7 的壳完成，本层只负责状态同步与保留。
8. **后视镜/夜间 gate**（设计稿 §10 P4 门禁）尚未做视觉验证。
9. **玩家离开车道图时的车流**：Director 会锁定最后的路网锚点、把生成带放宽到 `OffGraphSpawnBandRadius`
   并在回收时以锚点为参考，但**未加载区块里的生成点会被拒绝**（`chunk=`），所以车流会随世界卸载而稀疏到零。
   这是有意的"不穿越未加载世界"约束；如果要"玩家在野外也能看到远处路网车流"，需要与流式加载策略一起设计。
10. **MapDriveTest 不是密度演示场景**：其巴士出生点距最近车道 111 m 且会驶离路网覆盖范围（见 §6.2）。
11. **`LaneOccupants` 必须在所有回收路径释放**：`RequestRecycle`（立刻释放）与 `ReleaseCar(TrafficId)`
    （核 Retired 事件兜底）两条路径都要移除占用，否则 lane 会被永久标记为"已占"，生成配额全被拒绝。
12. **任务评分已接入交通事件源（2026-11-14）**：`RouteDriveController.OnVehicleBodyEntered` 对
    `WorldPhysicsLayers.Traffic` 刚体按相对速度发 `0x0C`（−100；0.1 m/s 门槛、5 s actor 锁定）；
    `RouteDriveTestScene` 用 `TrafficRuleApproachTable` + `TrafficSignalController.GetGroupState` 判定
    停止线越线，发 `0x0E`（红灯 −200）/`0x0F`（绿灯 +30），自检打印 `approaches=379 plans=70 crossings=N`。
    仍缺 `0x01/0x07/0x09/0x0B` 等 inference 事件的交通触发源（证据不足保持中立）。
13. **任务场景车流密度受出生点约束**：schoolbus2 出生点距最近车道 23 m、airport1 55 m，稳态约 8 辆；
    这是 170–220 m 生成带 + 每 200 m ≤8 辆 + 每 lane ≤1 辆的人口政策（§4.1）决定的，调高
    `BUSDRIVER_TRAFFIC_MAX` 不会显著变密。
14. **事故车视觉贴地是竖直射线近似**：只从壳原点向下探 Road|Terrain、沿世界 +Y 抬最多一个轮腔
    （见 §2.8），不做地形法线对齐，也不检测残骸是否压在另一辆事故车/道具顶上；坡面与台阶边缘误差上限
    约一个轮腔，翻车姿态按 clamp 不抬升。
15. **事故车恢复是运动学机动**：只处理"停稳且仍在本车道附近"的残骸（横向 ≤12 m、直立 `up.Y≥0.85`、
    最近 1 s 无非地面接触）；翻车/撞飞过远/持续被挡则 45 s 后仍走回收。机动在运动学壳上执行
    （期间短暂不参与物理锁存），rejoin 不做间距校验、交还速度恒 0，细节与限制见
    `docs/ai-traffic-p4-recovery.md` §9。

## 9. 实现陷阱备忘

- **`System.Environment.Exit` 不能用**：Godot 帧内会 `CLR: Assert failure(... managed code after the .NET runtime thread state has been destroyed)`，
  shell 看到 127。所有回归场景用 `GetTree().Quit(code)`。
- **Godot C# 没有 `Basis(Quaternion)` 构造**：用 `QuaternionToBasis()`；`new Basis(Vector3)` 也不存在，欧拉角用 `new Basis(Quaternion.FromEuler(v))`。
- **`Node3D` 不在树内时 `GlobalPosition` 读写无效**：探针/壳必须先 `AddChild` 再写全局变换，否则读到零变换。
- **回收不能用 `_cars` 二次校验**：`RequestRecycle` 会立即从 `_cars` 移除车辆，回收队列必须直接信任 `TrafficId`
  （核侧 `RetireIfPresent` 对失效 id 幂等 no-op）。
- **事故车租约必须在 `RequestRecycle` 里释放**：只放在 `Retired` 事件处理里会漏（车辆已被提前移出 `_cars`）。
- **`WaitFrames` 必须真等待**：`await ToSignal(tree, ProcessFrame)` 不能写成 `_ = ToSignal(...)`，否则断言在生成前就执行。
- **AI 车高模不含轮子，LOD 自带轮子**：高模 `<name>.pmd` 只是车身（最低顶点比原点高 0.12–0.45 m 就是轮腔），
  轮子是独立的 `/vehicle/wheel/<idx>/wheel.pmd`，索引来自 `!desc.sii` 的 `wheel_f`/`wheel_r`；
  而 `lod.pmd` 在 **18/19 款**车里把轮子烘进了网格（`TrafficModelInfo.LowIncludesWheels`，由最低顶点是否
  落到地面判定；`mustang` 是例外，LOD 也没轮子）。所以：① 资产库 `groundY = wheelRadius`（不是按 AABB 对称推）；
  ② 渲染池只在显示**高模**时挂/显示 4 个轮子，显示自带轮子的 LOD 时必须隐藏，否则一辆车 8 个轮子；
  ③ 贴地硬指标看根节点 y vs 路面，再用"车身-路面间隙 ≤ 轮半径 + 0.25 m"辅助断言轮腔被填满。
- **`Duplicate()` 会复制 `Visible`**：车轮原型必须隐藏（不渲染），但 `prototype.Duplicate()` 出来的轮子
  也继承 `Visible=false`——**每辆车都不可见**且节点计数/贴地断言全都正常，只有肉眼看才发现。
  `TrafficWheelVisuals.AddWheel` 因此显式 `node.Visible = true`；集成测试新增"近档 4 轮可见"断言防回归。
- **渲染池档位计数要在 `Release` 里归零**：回收只把 `Root.Visible=false` 时 `Near/Mid/Hidden` 会滞留，
  `Describe()` 与基于计数的调试/测试就会失真（`Release` 现已 `SetTier(Hidden)`）。
- **车头朝向**：SCS 的 PMD/PMG 原始模型车头朝 **-Z**，渲染根节点局部 -Z 也是世界前向 → `ModelYawDegrees=0`。
  **旧默认 180° 会让全车队倒着开**（2026-10-25 修复）；断言要取**车体子节点**的 `-Z`（`TryGetVisualBases`
  的 `bodyBasis` 取负），不是 `+Z`；另加逐帧"视觉前向 · 实际位移方向 > 0.95"断言防回归。
- **车轮挂点空间**：PMG locator 是**模型空间**（车头 -Z），资产库转车辆空间时 x/z 取反；车辆空间（+Z 前、
  -X 物理右）再挂在绕 Y 转 180° 的 `Wheels` 节点下换到渲染根空间（根 -Z 前、+X 物理右）。
  忘了其中任何一步都会把前轮挂到车尾/左右翻转。
- **wheel locator 识别**：匿名 locator（`Name` 为空）且 `rotation` 的 X/Z 分量 ≈±0.707、Y/W≈0；
  别用"位置接近地面"之类的几何猜测——`ambulance` 有两个匿名后门标记，`rotation=(0,0,1,0)`，靠 rotation 区分。
  位置 Y 就是轮心高度（等于共享轮模型半径 ±15 mm），前/后由模型 Z 符号区分（车头 -Z）。
- **贴地/朝向断言必须在 `PumpChunks()` 期间做**：chunk 管理器每帧把相机搬回玩家上方，取证相机要先用
  `SuppressChunkCamera=true` 挡掉（否则构图失效）。
