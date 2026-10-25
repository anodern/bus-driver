# AI 交通系统：状态板

最后更新：2026-10-25（Lead，P0–P4 全部交付；MapDriveTest / MapTest 默认开启调试车流）。
总体方案：`docs/ai-traffic-system-design.md`；勘误/契约：`docs/ai-traffic-impl-plan.md`（冲突以它为准）。
**在途 WIP（明天继续）**：`docs/ai-traffic-wip-2026-10-25.md` —— 用户实测两个 bug（AI 车头朝后、无信号路口无故停车）的根因、task-15/task-16 状态、未提交改动与复核命令。

## 阶段状态

| 阶段 | 状态 | 负责人/任务 | 门禁证据 |
|---|---|---|---|
| 方案验证 + 勘误 | ✅ 完成 | Lead | `docs/ai-traffic-impl-plan.md` §1（事实 + M1–M9） |
| P0.0 引擎门禁（4.8/Jolt custom_integrator 时序） | ✅ 可行 | `p0-collision` / task-2 | `docs/ai-traffic-p0-collision.md` §2（6 run 数值表） |
| P0 碰撞接管原型 | ✅ 完成（44/44） | `p0-collision` / task-2 | `TrafficCollisionTest PASS` exit 0；Lead 独立复跑通过 |
| P1 车道图 | ✅ 完成（5779 lanes；三处几何缺陷修完后 audit 全绿、93 checks） | `lane-graph` / task-1、task-11、task-12 | `--traffic-graph-audit PASS`（opposed=0、broken=0、unmarkedInterior=0）；`--traffic-graph-tests` 93/93；`TrafficGraphTest PASS`；Lead + sim-core 交叉复核 |
| P2 顺序模拟 | ✅ 完成（94/94 checks） | `sim-core` / task-4 | `--traffic-sim-tests PASS` exit 0；Lead 复跑 94/94 |
| P3 并行 + 基准 | ✅ 完成（真实图 N=500 w4 p95 0.234 ms，余量 8.5×；跨 worker hash 全等） | `sim-core` / task-5、task-8 | `TrafficBench PASS`（合成 + `--realmabench` 四门禁）；顺序 0 B/tick |
| P4 前置：区块桥接 | ✅ 完成（37 checks） | `scene-bridge` / task-3A | `TrafficChunkBridgeTest PASS` exit 0；MapStreamTest PASS；Lead 复跑 |
| P4 前置：资产库 | ✅ 完成（19 款） | `scene-bridge` / task-3B | `TrafficAssetTest PASS` exit 0；`artifacts/traffic-assets-preview.png` |
| P4 物理桥接 | ✅ 完成（55 checks + 真实图 30 checks） | `p0-collision` / task-7、task-10 | `TrafficPhysicsBridgeTest PASS`；`TrafficPhysicsRealMapTest PASS`；Lead 复跑 |
| P4 渲染/场景集成 | ✅ 完成（真实图 32 车 62 checks：贴地 Δy≤0.016 m、yaw 偏差 0.000°、220 m 视野 12 辆、无游离壳） | `scene-bridge` / task-6 | `TrafficIntegrationTest PASS`；`MapDriveTest` + `BUSDRIVER_TRAFFIC=1`；截图 `artifacts/lead-traffic-anchor.png` |
| P4 物理收尾（出生贴地/建筑重叠） | ✅ 完成（出生穿透 3/20→0；R7 建筑 20/20 clear） | `p0-collision` / task-13 | `TrafficPhysicsRealMapTest` 36 checks PASS |
| P4 真实图基准 | ✅ 完成（四门禁 PASS，N=1000 重叠 0） | `sim-core` / task-8 | `--realmabench` PASS；`docs/ai-traffic-p4-realmbench.md` |
| P4 人口政策标定 | ✅ 完成（cap 120/200/500 感知一致 → 推荐 120 / 170–220 m / 300 m / 650 m / cell 8） | `sim-core` / task-14 | `--directorpolicy` PASS；`docs/ai-traffic-p4-director-policy.md` |

## 已验证的既定事实

- 4.8/Jolt：接触在双方 `_IntegrateForces` 入口可见且冲量已施加，同帧 `_IntegrateForces` 先于 `_PhysicsProcess`；`custom_integrator=true` 不吞碰撞响应但屏蔽默认重力（锁存时置 `false` 恢复）。
- 接管唯一合法路线：IF 见接触即刻锁存并停写；`_PhysicsProcess` 写目标 + `body_entered` 锁存会损失首冲量 15%（实测 −18.07 vs 理论 −21.33 m/s）。
- 基站/基线（Lead 复跑通过）：两处 build 0 错；`VehicleDynamicsTest` 8/8；`VehicleSystemsTest` 40 项；`MapDriveTest` + `BUSDRIVER_MAP_STREAM_TEST=1` PASS。
- 交通资产实际 19 款（不是 25；`police1` 只有贴图无 `!desc.sii`），全部解析成功。
- 玩家 mask 已加 Traffic 层（`src/vehicle/physics/VehicleController.cs:173-176`，M6）：改后 Lead 复跑 8/8 动力学 + 40 项系统回归均 PASS；AI 壳 layer=Traffic(16)、mask=Road|Terrain|Traffic|Vehicle。
- P4 生产链路（Lead 复跑）：`TrafficIntegrationTest` 62 checks PASS；`BUSDRIVER_TRAFFIC=1 BUSDRIVER_TRAFFIC_MAX=40` 下 `MapStreamTest` 仍 PASS（交通与区块流共存）；非 headless 截图 `artifacts/lead-traffic-anchor.png`（5 车贴地、朝向与车道一致）与 `lead-traffic-closeup.png`。
- 出生位姿必须过 `TryResolveSpawnPose`（5 点 raycast + 法线 + 4 cm 余量 + 1 cm 求解器余量）与 `IsSpawnPoseClear`（分类 road/terrain/building-or-prop/vehicle/traffic）；修前 3/20 出生首帧即 INITIAL_OVERLAP（最大 362.2 N·s），修后 0/20。

## 提交记录

| commit | 内容 |
|---|---|
| `3811e8e` | docs(traffic): 验证并修正设计稿（design 副本 + impl-plan + 本状态板） |
| `85a3bba` | feat(traffic): P0 碰撞接管原型（`src/traffic/dev/P0/` + `TrafficCollisionTest` + P0 报告） |
| `31ccb9f` | feat(traffic): P4 前置（区块物理保留 `WorldChunkManager.Traffic.cs` + 19 款 AI 车资产库 + `Traffic=16` 物理层） |
| `830ac71` | feat(traffic): P1 全图车道图（`src/core/traffic/graph/` 9 文件 + 审计/测试工具 + 可视化场景 + p1 文档） |
| `764491a` | feat(traffic): P2/P3 顺序/并行模拟核心（`simulation/` + `jobs/` + 94 项模拟测试 + p2/p3 文档） |
| `c376a39` | feat(traffic): P3 基准工具（`tools/BusDriver.TrafficBench/`）+ 阶段状态 |
| `e018eb6` | fix(traffic): 路口 id 全局唯一（distinct 4→308）+ 单向车道取证 |
| `533fac5` | fix(traffic): 反向车道按行进顺序采样（947 条 Forward 反向 + 1166 条断裂链接 → 0） |
| `79422d1` | fix(traffic): 路口内部 connector 继承路口 id（1295 条，N=1000 重叠根因） |
| `71b5dc6` | feat(traffic): P4 物理桥接（运动学壳 + 接触即锁存 + 55 项桥接/30 项真实图物理检查） |
| `32a62c7` | feat(traffic): P4 真实图基准（四门禁 PASS）+ 后继剔除 AI 禁行车道 |
| `1c73cde` | feat(traffic): 出生贴地（5 点探测）+ 出生 clearance 查询（出生穿透 3/20→0） |
| `004afd9` | feat(traffic): director 人口政策标定（推荐 cap 120 / 生成 170–220 m / 回收 300 m / 事故 650 m / cell 8） |
| `911dc8b` | feat(traffic): P4 场景集成（Director + 渲染池 + MapDriveTest 挂载 + 玩家 Traffic mask + 62 checks） |

未提交的业务改动（路线停站/存档/高分，34 文件）始终留在工作区。

## 每阶段必跑的既有回归（不得回归）

```powershell
dotnet build "Bus Driver.csproj"
dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release
& 'D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn      # 8/8 PASS
& 'D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn       # 40 项 PASS
# MapDriveTest 无头自检：BUSDRIVER_MAP_STREAM_TEST=1
```

## 决策日志

- 2026-10-24：采纳设计稿架构；修正 9 项（impl-plan §1.2）。
- 2026-10-24：P0.0 判定"可行"，**不降级**；生产桥接按 impl-plan §4.4 的 IF-锁存路线。
- 2026-10-24：车道图/模拟/桥接三线并行；写域互斥；P2 输入契约为 `src/core/traffic/simulation/ITrafficGraphSource.cs`，P1 负责提供 `TrafficGraphSource` 适配器。
- 2026-10-24：场景脚本退出一律用 `GetTree().Quit(code)`，不用 `Environment.Exit`（headless 下会被 CLR assert 变成 127）。
- 2026-10-24：提交策略——每阶段只 add 交通路径；开工前 34 个未提交的业务改动（路线停站/存档/高分）不混入交通提交。
- 2026-10-24：P2 不做换道（设计稿 §5.5 明确换道属第二版）；P3 基准中"换道争用"场景标 N/A，不为它造数据。
- 2026-10-24：P3 并行默认开启（auto=min(4, Proc-2)），但保留 `Workers=1` 一键回退与 `<256` 辆内联；顺序路径为默认回退与基准基线。
- 2026-10-24：`bench-output/` 加入 .gitignore（基准产物为生成物，不入库）；`artifacts/` 同理。
- 2026-10-24：P4 拆两线并行——task-7 物理桥接（p0-collision，P0 专家）与 task-6 导演/渲染/场景集成（scene-bridge）；物理 API 契约先出文档再并行开发。
- 2026-10-24：整路口互斥是**正确但保守**的语义（一次只允许一辆车持有路口）；真实图吞吐代价 stopped 15.5/36.2/50.6%（N=200/500/1000）属已知限制，改进（按冲突方向分级互斥/脉冲放行）留第二版；P4 用 spawn 配额把密度压到体验舒适区（每 lane ≤1、总数 ≤120–500、每 200 m ≤8、只用最大连通分量）。
- 2026-10-24：P1 图三处几何缺陷（Forward 与行进反向 947 条、后继链接断裂 1166 条、路口内部段无 JunctionId 1295 条）全部由"真实图长跑 + 审计断言"逼出；教训：图数据必须自带硬断言（方向一致性、链接连续性、路口归属），否则模拟侧只能靠 20 分钟长跑才发现重叠。
- 2026-10-24：`ambiguousInteriorJunctions=130`（同一 prefab 多条入口链触达同一内部段）保留"先到先得"、不按几何猜；若 P4 桥接在不同入口方向复现重叠，首选切换"一 placement 一个 footprint id"（互斥更粗、吞吐更低）。
- 2026-10-24：`Traffic` 层不纳入 `KinematicGroundContactLayers`（两车接触=事故语义）；代价是 Director 必须保证运动学壳互不重叠（生成间距纵向 ≥6.5 m / 横向 ≥2.4 m + OBB 检查）。
- 2026-10-24：Director 默认值以实测为准（task-14）：`MaxVehicles=120`、生成 170–220 m、回收 300 m、事故车保留 650 m、每 200 m ≤8 辆、每 lane ≤1 辆、只用最大连通分量；cap 不是旋钮（120/200/500 感知相同），每格配额才是。
- 2026-10-24：出生位姿一律走 `TryResolveSpawnPose → IsSpawnPoseClear → SpawnShell`；单点地面高度落位会让 4.5–9 m 长的壳在坡度/曲率段埋地（实测 3/20）。
- 2026-10-24：P4 收口——三个交通门禁场景（P0 碰撞 44、物理桥接 55、真实图物理 36、区块桥接 37、资产 19、图测试 93、模拟 94、集成 62）+ 既有回归（8/8、40 项、MapStreamTest）全部 PASS，交通 P0–P4 提交链 13 个 commit 完成。
- 2026-10-25：`scenes/dev/MapDriveTest.tscn` 的 `TrafficIntegration` 节点改为**默认开启**（`Enabled=true`），便于在编辑器里直接调试车流；`BUSDRIVER_TRAFFIC=0` 可一键关回基线，`BUSDRIVER_BENCH=1` 时自动休眠以保持既有性能基准口径（显式设 `BUSDRIVER_TRAFFIC` 仍可覆盖）。
- 2026-10-25：新增调试旋钮 `BUSDRIVER_TRAFFIC_NEAR=1`（或 attachment 的 `DebugCloseSpawns`）：生成带压到 40–160 m、"视距内不生成"放宽到 20 m，让车流立刻出现在视野里；代价是车辆会在视野内凭空出现，只用于调试。MapDriveTest 默认出生点距最近车道 111 m（桥面高差），不驱动到路网上时车流天然稀疏——attach 日志会打印 `nearestLane=...` 与 `nearest lane id=<id> at (x,y,z)` 便于判断/改出生点；NEAR 模式下若玩家仍离车道 >30 m，会把巴士挪到最近车道（打印 `snapped player onto lane ...`）。
- 2026-10-25：`scenes/MapTest.tscn` 也挂上 `TrafficIntegration`（`Enabled=true`）：该场景没有 `VehicleController`，attachment 退化为**用自由相机当玩家**（车流围绕相机生成/回收，飞到哪跟到哪）；区块管理器由 `MbdSceneBuilder` 内部创建、自动接上就绪门控。`BUSDRIVER_TRAFFIC_NEAR=1` 可把生成带压到 40–160 m 近距离观察。
