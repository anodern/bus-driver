# AI 交通系统实现计划（勘误版）

本文是 `docs/ai-traffic-system-design.md` 的验证结论与落地契约。设计稿仍是总体方案；凡冲突处**以本文为准**。

## 1 验证结论（证据只列事实）

已用真实数据核对设计稿的前提假设。证据文件：`artifacts/traffic-feasibility/audit.json`（原审计）与 `recon/`（不入库）。

### 1.1 数据面（已证实）

| 事实 | 证据 |
|---|---|
| 地图总量：7615 origins，16547 nodes，1216 road 段，361 terrain 节点，179 个 NoTraffic 标记 | `artifacts/traffic-feasibility/audit.json` |
| 17 种路型被实际使用，117 种 prefab 被道路引用，36 个 slot，544 段曲线，324 个端口，421 条 next，421 条 prve | 同上 |
| MBD `Road`（节点对）含曲线句柄/端口/flag/`distance` | `src/core/fs/MbdFile.cs:165-330`；`Flag NoTraffic = 0x400000` :313 |
| PDD `Road` 曲线与端口（起终点及连接端口索引） | `src/core/fs/PddFile.cs:131-195` |
| road.def 字段（roadSize/roadOffset/laneCountLeft/laneCountRight/laneOffset 等） | `src/core/fs/RoadDefLoader.cs:74-88` |
| Bezier 控制点：`C1 = P0 + D0·tangent/3`（与 PDD 的 `curve.length/3` 不是同一字段） | `src/core/world/SignPlacement.cs:60-95`；对照 `src/world/PddCurveSampler.cs:72-85` |
| prefab 放置（位置+朝向+世界偏移修正） | `src/world/PrefabSpawner.cs:27-59`；`src/world/WorldCoordinateFix.cs:12-23` |
| 物理层常量：1=road 2=terrain 3=vehicle 4=trigger | `src/world/WorldPhysicsLayers.cs:5-9` |
| 玩家车辆 `CollisionLayer`/`Mask` 不含 vehicle 层 | `src/vehicle/physics/VehicleController.cs:172-173` |
| 交通资产：`base/vehicle/ai/` 下 19 款车（20 个目录中 police1 只有贴图、无 `!desc.sii`），各 `!desc.sii`（`traffic_model`：low_model_desc/speed/speed_class/wheel_f/wheel_r）+ pmc/pmd/pmg；`src/loaders/` 已有 PMD/PMG 管线可复用 | 本地 `base/` 实测 + `src/loaders/*` |
| 确定性 RNG | `src/core/world/Mt19937.cs` |

### 1.2 修正项（M1–M9）

- **M1 区块生命周期钩子缺失**：`WorldChunkManager`（`src/world/WorldChunkManager.cs`：`UpdateStreaming` :194-228、`LoadChunkAsync` :241-310、`UnloadChunk` :330-364）没有"区块就绪 / 卸载前 / 物理保留"接口，交通系统无法感知流式加载。→ 以 partial 文件 `WorldChunkManager.Traffic.cs` 增加事件式钩子，不改原逻辑（scene-bridge 执行）。
- **M2 玩家碰撞掩码**：玩家 `CollisionMask = road|terrain|trigger`，**撞不到 AI 车**。接管判定必须依赖 Jolt 接触，因此要加入 vehicle 层；改后必须复跑既有 8/8 动力学与 40 项系统回归。
- **M3 车道数语义**：`roadSize` 是路面**半宽**，路面横向范围 `±(roadSize+roadOffset)`（`src/roads/RoadMeshGenerator.cs:57-62,171-215`）；`laneCountLeft/Right` 强候选语义是"同向分隔线条数"，故 `lanesPerSide = laneCountX + 1`。抽样验证 city4_s4.5（9 m/2=4.5）、city9/hw9（18 m/4=4.5）成立；但 `city 2_l_OneWay`（4.5/2+1=1.5 m）矛盾 → 单向路型语义必须由 P1 用 PDD 曲线横向偏移定论，**不得凭经验硬编码**。
- **M4 `Road.distance`（u8）语义未取证**：不得当作密度/限速使用，只能原样带入车道图并标注 `unknown`。
- **M5 `custom_integrator` 行为未证实**：4.8/Jolt 下 integrator 与物理步的时序只是假设。P0 先做 P0.0 逐物理步时序实测（true/false 各一次），据结果决定接管实现；不通过则退回设计稿 §7.1 降级路线。
- **M6 玩家 mask 改动与既有回归耦合**：mask 改动放在 P4 集成前单独提交，不得与动力学改动混一起（便于二分）。
- **M7 静态缓存非线程安全**：`Cache`/`RoadDefLoader` 静态缓存不支持并发读构建 → **烘焙（bake）阶段单线程读 VFS**；烘焙产物不可变后，模拟线程只读，天然安全。
- **M8 资产加载成本**：25 款车 × pmc/pmd/pmg，不能每辆 AI 车各自解析；必须在 `TrafficAssetLibrary` 中按模板缓存共享 `Mesh`/材质，实例只做 `MultiMesh`/共享网格实例化。
- **M9 确定性**：模拟必须用 `Mt19937`（`src/core/world/Mt19937.cs`），禁止 `Random`；并行阶段每个任务块用自己的 RNG 流，结果须与顺序执行逐位一致。

## 2 契约

### 2.1 写域（互斥）

| 区域 | 所有者 |
|---|---|
| `src/core/traffic/graph/`、`src/core/traffic/bake/`、`src/traffic/dev/Graph/`、`scenes/dev/TrafficGraphTest.tscn`、`docs/ai-traffic-p1-graph.md` | lane-graph |
| `src/traffic/dev/P0/`、`scenes/dev/TrafficCollisionTest.tscn`、`docs/ai-traffic-p0-collision.md` | p0-collision |
| `src/world/WorldChunkManager.Traffic.cs`、`src/traffic/TrafficAssetLibrary.cs`、`scenes/dev/TrafficChunkBridgeTest.tscn`、`scenes/dev/TrafficAssetTest.tscn`、`docs/ai-traffic-p4-bridge.md` | scene-bridge |
| `src/core/traffic/sim/`、`src/traffic/dev/Sim/`、`--traffic-sim-tests`、`docs/ai-traffic-p2-sim.md` | sim-core |
| `src/core/traffic/jobs/`、`tools/BusDriver.TrafficBench/`、`docs/ai-traffic-p3-parallel.md` | sim-core（P3，task-5） |
| 玩家 `CollisionMask`、`MapDriveTest` 集成、提交 | Lead |

`tools/BusDriver.Smoke/Program.cs` 各分支只允许加一行分派；合并冲突由 Lead 处理。

### 2.2 车道图 API（核心契约，P1 与 P2 双方按此实现）

命名空间 `BusDriver.Core.Traffic`，纯 core、零 Godot 依赖、几何用 double。

```csharp
// 不可变烘焙产物
public sealed class TrafficGraph {
    public IReadOnlyList<TrafficRoad> Roads { get; }
    public IReadOnlyList<TrafficLane>  Lanes { get; }
    public readonly struct TrafficRoad {          // 一条道路段
        public int   Id;                          // 稳定 id = MBD 序内序号
        public int   OriginId;                    // MBD origin id
        public int   RoadTypeId;                  // road.def 索引
        public int   LanesPerSide;                // 由 M3 语义推导，>=1
        public double WidthMeters;                // 路面全宽
        public bool  OneWay;
        public bool  NoTraffic;                   // Flag 0x400000
        public int   NextRoadId, PrevRoadId;      // -1 = 无
        public int   PortStart, PortEnd;          // PDD 端口索引
        public int   FirstLaneId, LaneCount;      // Lanes[] 的连续区间
    }
    public readonly struct TrafficLane {          // 一条有向车道中心线
        public int    Id, RoadId;
        public bool   Forward;                    // true = 沿 MBD 节点顺序
        public double OffsetMeters;               // 相对路面中线（物理右侧 = -X 方向为正？见 §4.3）
        public double Length;
        public int    NextLaneId, PrevLaneId;     // -1 = 断开
        public bool   AllowSpawn;                 // NoTraffic/过短/断头 => false
    }
    // 曲线查询（s ∈ [0, Length]）
    public bool TrySample(int laneId, double s, out LaneSample sample);
    public readonly struct LaneSample {
        public double X, Y, Z;      // FsVec 世界坐标
        public double Tx, Ty, Tz;   // 单位切向（行进方向）
        public double Yaw;          // 车头朝向（rad，与 VehicleController 约定一致）
    }
    // 最近车道吸附（供接管/出生/流式加载）
    public bool TryProject(double x, double y, double z, double maxDistance, out LaneProjection p);
    public readonly struct LaneProjection { public int LaneId; public double S; public double Distance; public bool Forward; }
}

public static class TrafficGraphBaker {
    // 单线程读 VFS 烘焙（M7），返回不可变图；build 失败抛 TrafficBakeException 并带诊断行
    public static TrafficGraph Bake(IVirtualFileSystem vfs);
    public static TrafficGraph LoadFromJson(string path);
    public static void SaveToJson(TrafficGraph graph, string path);
}
```

### 2.2a P2 输入契约（已落地，P1 必须适配）

P2/P3 不直接依赖 P1 图的内部结构，而是消费 `src/core/traffic/simulation/ITrafficGraphSource.cs`
（`src/core/traffic/simulation/` 既为契约实际目录，原文 §2.2 的 `sim/` 作废）：

```csharp
public struct SourceLane {
    public int   Id; public TrafficLaneKind Kind;
    public float Length, Width, SpeedLimit;
    public int   LeftLane, RightLane;     // -1 = 无相邻同向车道
    public float StopLineS;               // -1 = 无停止线
    public float MaxAbsCurvature;
    public bool  AiForbidden;
    public int   SourceOrigin, SourcePddNode, JunctionId; // -1 = 非路口
}
public interface ITrafficGraphSource {
    int Version { get; } int LaneCount { get; }
    void GetLane(int lane, out SourceLane info);
    void GetSamples(int lane, out ReadOnlySpan<Vec3> positions, out ReadOnlySpan<Vec3> forwards, out ReadOnlySpan<float> sValues);
    void GetSuccessors(int lane, out ReadOnlySpan<int> successors);
}
```

P1 在 `src/core/traffic/graph/` 提供不可变烘焙图 `TrafficLaneGraph`（public `TrafficLaneGraphBuilder` /
`TrafficGraphBuilder.Build(MbdFile)`）；P2 侧适配器为 `src/core/traffic/simulation/TrafficLaneGraphSource.cs`
（`TrafficWorld(TrafficLaneGraph, settings, executor)` 便捷构造）。纯 core、只读、无逐帧分配。
**最终 API 以 `docs/ai-traffic-p2-sim.md` §2 与 `docs/ai-traffic-p3-parallel.md` 为准**（本节的
`TrafficGraphSource` 命名已作废；下文 `Vec3` 即 `TrafficVec`）。
无法从 MBD/PDD/road.def 直接得到的列（StopLineS / MaxAbsCurvature / lane 级 SpeedLimit）允许用有依据的默认值，
但必须写进 P1 文档的"来源/默认合法性"表。

### 2.3 PoseSnapshot（渲染/接管共享）

以 `src/core/traffic/simulation/TrafficTypes.cs` 的 `PoseSnapshot` 为权威实现（每个 tick 写入双缓冲数组，
含 Id/Generation/Slot/位置(压缩)/Speed/S/LaneId/WheelAngle/Odometer 等），P4 渲染池只读该数组；
被物理接管的实体由 Jolt 刚体位姿直读（`PhysicsOwned` 语义在 P2 文档化）。

渲染层每帧插值 `PoseSnapshot`；接管瞬间 `PhysicsOwned=true` 后渲染层停止插值（由刚体位姿直读）。

## 3 阶段与门禁

- **P0 碰撞接管**：P0.0 时序实测 → 八场景无头回归（12 车碰撞率 + 玩家碰撞 + 稳定性）；输出 `TrafficCollisionTest PASS/FAIL` exit 0/1。
- **P1 车道图**：烘焙全图 → 断言 17 路型 profile、无孤立/重复端口、可连通性（`next`/`prve` 与 PDD 端口一致）、长度合理（0.5–200 m 段占比）、`--traffic-graph-tests` 无头通过。
- **P2 顺序模拟**：IDM 跟驰 + 路口让行 + 玩家阻挡 + 接管剔除；`--traffic-sim-tests` 确定性（同 seed 逐位一致）。
- **P3 并行**：`--traffic-bench` 输出 N 车/线程串行 vs 并行耗时，加速比与逐位一致性；交互帧预算 < 2 ms。
- **P4 集成**：区块钩子 + 资产库 + 渲染池 + `MapDriveTest` 交通跑通；玩家 mask 改动后既有回归全绿。

## 4 实现决定

1. **烘焙产物**：`TrafficGraph` 可序列化为 JSON（人工可读，diff 友好），兼作回归快照；烘焙结果不入 base/。
2. **几何**：Bezier 采样在 `src/core/traffic/graph/`，复用 `SignPlacement` 公式；每段采样 16–32 点，端点到切向用解析导数。
3. **车道横向偏移方向**：以"沿曲线切向 T，右侧 = normalize(T × up)"，物理右侧 = -X 约定在采样输出中体现，由 A 在 P1 文档固化后 B 遵循。
4. **接管（P0.0 实测定论，2026-10-24）**：4.8/Jolt 下 `custom_integrator = true` **可行且必须**：
   - 接触在两刚体的 `_IntegrateForces` 入口可见（`GetContactCount()/GetContactImpulse()>0`，冲量已施加），
     同一物理帧内 `_IntegrateForces` **先于** `_PhysicsProcess`。
   - 生产桥接唯一合法路线：在 `_IntegrateForces` 里见接触即刻锁存 `PhysicsOwned=true` 且**本帧起不再写速度/位姿**，
     锁存同时把该 body 的 `CustomIntegrator=false`（恢复默认重力/阻尼，实测 CI=true 时 drop=0）。
   - **禁止**"`_PhysicsProcess` 写目标 + `body_entered` 锁存"：实测首次冲量被回写破坏 15%（settled −18.07 vs 理论 −21.33 m/s）。
   - 质量取车款参数；同一 body/shape 锁存期间不重建，不重新接管（锁存不回写图）。
   - **物理层**：AI 碰撞壳用新增的 `WorldPhysicsLayers.Traffic = 16`（不是 Vehicle 层），壳 mask =
     `Road|Terrain|Traffic|Vehicle`（接管后要落地、互撞、并能撞玩家）；玩家 `CollisionMask` 追加 `Traffic`（M6）。
     这样玩家追加 traffic 层后不会与自己/挂车互撞。
5. **删除线**：`NoTraffic` 路段、断头路、过短（<2 m）车道不生成 AI。
6. **线程安全**：图不可变；模拟线程只读图；UI/Godot 线程只消费 `PoseSnapshot` 快照数组。
7. **无头优先**：所有门禁通过 Godot `--headless --fixed-fps 60` + 退出码；Smoke 侧命令用于纯 core 校验。

## 5 风险

| 风险 | 缓解 |
|---|---|
| API 契约被两边各自解释 | 本文件 §2.2 为准；A 先提交 `TrafficGraph` 接口桩，B 编译期绑定 |
| 车道数语义错误导致 AI 逆行/压线 | M3 抽样 + 单向路型强制 PDD 证据；允许 profile 覆写表 |
| 物理接管后帧率抖动 | 只对接管车开物理，其余纯运动学；渲染池按距离分级 |
| 流式加载与交通状态不一致 | 区块钩子事件化；`ResetTrafficStreaming` 在 dev 场景重载 |
| 玩家 mask 改动破坏既有回归 | M6 单独提交 + 全量复跑 |
