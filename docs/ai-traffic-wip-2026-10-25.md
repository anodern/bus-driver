# AI 交通：2026-10-25 工作区状态与交接（WIP）

保存时间：2026-10-25 上午（Lead）。HEAD = `10a5c61`（MapTest 默认开调试车流）。本文记录**未提交**的在途改动与明天继续的入口。

## 1. 用户实测反馈（本轮的修因）

1. **AI 车全部"头朝后"行驶**（车头与行进方向相反）。
2. **没有红绿灯控制的路口也会停下来等**（车流在路口走走停停）。

### 1.1 根因（已核实，勿重复排查）

**朝向反向**：SCS 的 PMD/PMG 原始模型车头朝 **-Z**（`src/vehicle/VehicleCoordinateFix.cs` 的
`ModelYawCorrection = π` 就是给玩家车转 180° 去对齐"物理 +Z = 车头"的）。而 `TrafficRenderPool` 的渲染根节点
基来自 `TrafficDirector.BasisFrom`：`new Basis(f×u, u, -f)`，**根局部 -Z 就是前进方向**——原始模型本来已对齐，
`TrafficRenderPool.ModelYawDegrees = 180` 又把车头转到 +Z（后退方向）→ 全车队倒开。车轮也按"车辆空间 +Z 前"
坐标直接挂在根节点下 → 前轮挂到车尾。旧 `TrafficIntegrationTest` 用"车体 +Z"当车头断言，被这 180° 转绿了，
所以没抓到。**修复未开始**（负责的 scene-bridge 子代理本轮失败，没有落任何改动）。

**无信号路口停车**：`JunctionArbiter` 是设计稿第一版的**整路口单 holder 互斥**（一次只放一辆车，不分轨迹），
且当前无任何信号相位（`lightTime` 语义未取证、`Signals` 输入为空），所以全图每个路口都变成"单车轮流的
all-way stop"。设计稿 §5.4 本意就是"先保守互斥打通原型、再细分不冲突通道"。**修复已在途并基本完成**（见 §2）。

## 2. 当前未提交的在途改动（sim-core，task-16，被中断收尾）

新增/修改（全部已编译通过）：

| 文件 | 内容 |
|---|---|
| `src/core/traffic/simulation/JunctionConflicts.cs`（新） | 每路口 connector lane 集合 + 几何冲突矩阵（采样中心线最小 XZ 距离 < 平均宽×0.9 且高差 <1.5 m；合流/共享后继算冲突；数据不足保守冲突），确定性构建 |
| `src/core/traffic/simulation/JunctionArbiter.cs` | 整路口单 holder → **每路口多 holder**（上限 8），按 requestTick/Id 确定性排序，冲突才拒绝；信号停与出口容量规则保留；新增 `MaxConcurrentHolders/ConcurrentGrants/ConflictDenials` |
| `src/core/traffic/simulation/TrafficTypes.cs` / `TrafficWorld.cs` | 统计与设置接线：`TrafficSimSettings.WholeJunctionMutex` 默认 **false**（true = 旧单 holder A/B），`ConflictDenials` 等进 `TrafficTickStats` |
| `src/core/traffic/simulation/SyntheticGraphBuilder.cs` | 测试图辅助（十字/合流轨迹标注） |
| `tools/BusDriver.Smoke/TrafficSimulationTests.M2.cs` | 新增并发授予/交叉安全/无信号不停车/worker 稳定断言 |

**已验证（Lead 本轮复跑）**：
- `dotnet build "Bus Driver.csproj"` 0 错误、`tools/BusDriver.Smoke` Release 0 错误；
- `--traffic-sim-tests` **106/106 PASS**（原 94；新检查含 `junction-concurrency-active: maxConcurrentHolders=4 concurrentGrants=198`、
  `junction-concurrency-worker-stable: [4,4]`、`junction-overlap-free: violations=0 minGap=0.700m`）；
- realmabench/directorpolicy 的**修前/修后数字未落文档**（sim-core 被叫停时正在做这一步）；本轮已后台跑
  `bench-output/wip-realmabench.*` 留档。**当前 WIP 实测（与修前对照）**：

  | N | 修前 stopped% | WIP stopped% | WIP mean m/s | WIP heldMax | WIP p95 (w4) |
  |---:|---:|---:|---:|---:|---:|
  | 200 | 15.5 | **15.5** | 10.65 | 48 | — |
  | 500 | 36.2 | **30.2** | 6.71 | 96 | 0.131 ms |
  | 1000 | 50.6 | **44.8** | 4.33 | 150 | — |

  `TrafficBench real-map PASS`：build+SoA 177.3 ms、overlap=0、跨 worker hash 全等。denials 仍很大
  （200/500/1000 = 47 万/237 万/721 万），说明冲突矩阵可能过保守（同 prefab 内很多 connector 几何重叠被判冲突），
  或瓶颈已转移到**出口容量/下游排队**而不是路口互斥 —— 明天需要 A/B（`WholeJunctionMutex=true` vs 冲突阈值放宽）
  定位，再决定是否值得继续细分。

**未完成（明天先做）**：
1. sim-core 收尾：重跑 `--realmabench`（N=200/500/1000 × w=1/4 × 36000 tick）与 `--directorpolicy`（120/200/500），
   把修前 15.5/36.2/50.6%（视窗内 ~14%）→ 修后的 `stopped%`、mean speed、denials、p95、overlap、hash 写进
   `docs/ai-traffic-p2-sim.md`、`docs/ai-traffic-p4-realmbench.md`、`docs/ai-traffic-p4-director-policy.md`；
   并确认"无信号相位 → 冲突才让行，不是 all-way stop"写清楚。
2. 若 stopped% 未明显下降或 overlap 出现，先回归 `WholeJunctionMutex=true` A/B 定边界，再调冲突阈值。

## 3. 明天要做的另一条线（task-15，scene-bridge 本轮失败，需重新派）

`task-15` 原文仍在共享任务板上（revision 2，owner=scene-bridge，in_progress，无产出）：修 AI 车朝向反向，
要点见 §1.1，具体验收：
1. `TrafficRenderPool.ModelYawDegrees` 默认改 **0**（保留 export），注释改成"SCS 模型 -Z 车头、渲染根 -Z 前向"；
2. 车轮挂点 `WheelsRoot` 绕 Y 转 180°（保持 asset library 车辆空间坐标），确认左右轮不反；
3. `TrafficIntegrationTest` 改用**车身局部 -Z** 当车头断言，并加"视觉前向·位移方向 > 0.98"断言；
4. 非 headless 重拍 `artifacts/traffic-integration-anchor.png` / `-closeup.png`（车头格栅朝行驶方向、前轮在车头侧）；
5. 只改 `src/traffic/TrafficRenderPool.cs`、`src/traffic/dev/P4/Director/TrafficIntegrationTestScene.cs`、
   `docs/ai-traffic-p4-integration.md`。

## 4. 明天要做的收尾（Lead）

1. 收 task-15 / task-16 的改动，跑全量门禁：
   - 两处 build；`--traffic-sim-tests`；`--traffic-graph-tests`；`--realmabench`；`--directorpolicy`；
   - `TrafficIntegrationTest` / `TrafficPhysicsBridgeTest` / `TrafficPhysicsRealMapTest` / `TrafficChunkBridgeTest` / `TrafficAssetTest` headless；
   - 既有回归：`VehicleDynamicsTest` 8/8、`VehicleSystemsTest` 40 项、`BUSDRIVER_MAP_STREAM_TEST=1 MapDriveTest` PASS
     （MapDriveTest / MapTest 现在默认带交通）。
2. 提交（建议拆 3 个 commit）：
   - `feat(traffic): conflict-aware junction arbitration`（simulation + tests + 三份文档）；
   - `fix(traffic): face AI cars along travel direction`（render pool + integration test + 截图说明）；
   - `.uid`：本轮 Godot 导入生成的 43 个 `*.uid`（均为交通相关脚本）一并提交；
3. 用 `scenes/MapTest.tscn`（自由相机）非 headless 目视复核：车头朝前进方向、无信号路口不无故停车（可对比
   `BUSDRIVER_TRAFFIC_MAX=60` 与默认 120）；截图存 `artifacts/`。

## 5. 工作区其它未提交内容（**不是**交通功能，勿误提交）

- `scenes/dev/HighScoreBoardTest.tscn`、`scenes/dev/Traffic*Test.tscn`（Asset/ChunkBridge/Graph/Integration）：
  Godot 编辑器重新保存产生的 `load_steps`/`uid` 差异（用户编辑器会话的产物），保持未提交。
- `Bus Driver.csproj.old`：用户自己的旧备份，未跟踪。
- 其余 43 个 `*.uid` 是 Godot 为交通脚本生成的导入文件（AGENTS.md 要求提交）。

## 6. 复核命令（明天直接照抄）

```powershell
cd D:\Code\Godot\bus-driver
dotnet build "Bus Driver.csproj"
dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release
dotnet run --project tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release -- --traffic-sim-tests
dotnet run --project tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release -- --realmabench --vehicles 200,500,1000 --workers 1,4 --ticks 36000 --warmup 300 --out bench-output/final-realmabench
dotnet run --project tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release -- --directorpolicy --policies 120,200,500 --workers 1,4 --ticks 36000 --warmup 1200 --out bench-output/final-director-policy
$G='D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe'
& $G --path . --headless --fixed-fps 60 scenes/dev/TrafficIntegrationTest.tscn
& $G --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn
& $G --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn
$env:BUSDRIVER_MAP_STREAM_TEST='1'; & $G --path . --headless --fixed-fps 60 scenes/dev/MapDriveTest.tscn
```
