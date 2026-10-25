# AI 交通：2026-10-25 用户实测 bug 的修复记录（已完成）

状态：**已完成并提交**（2026-10-25 收尾）。用户实测的三个问题——①AI 车全部"头朝后"行驶、②没有红绿灯控制的
路口也会停下来等、③AI 车高模没有轮子（轮子须按 `!desc.sii` 的 `wheel_f`/`wheel_r` 加载）——均已修复，
并通过 sim/bench/Godot 无头全量门禁。

相关提交：`4c99fa6`（冲突感知仲裁起点）、`e11ee8d`（车头朝向）、`30ef554`（冲突净距调优 + denial 拆分）、
`cbe18c4`（director 生成政策 + 净距按车队宽）；车轮修复见 §3（同日追加提交）。三份阶段文档同步更新：
`ai-traffic-p2-sim.md`、`ai-traffic-p4-realmbench.md`（§5.4 A/B）、`ai-traffic-p4-director-policy.md`、
`ai-traffic-p4-integration.md`（车轮/LOD）。

## 1. AI 车头朝后

### 1.1 根因（已核实）

SCS 的 PMD/PMG 原始模型车头朝 **-Z**（`src/vehicle/VehicleCoordinateFix.cs` 的 `ModelYawCorrection = π`
就是给玩家车转 180° 去对齐"物理 +Z = 车头"的）。而 `TrafficDirector.BasisFrom` 给渲染根的基是
`new Basis(f×u, u, -f)`，**根局部 -Z 就是前进方向**——原始模型本来已经对齐，`TrafficRenderPool` 的
`ModelYawDegrees = 180` 又把车头转到 +Z（后退方向）→ 全车队倒开。车轮也按"车辆空间 +Z 前"坐标直接挂在
根节点下 → 前轮挂到车尾。旧 `TrafficIntegrationTest` 用"车体 +Z"当车头断言，被这 180° 转绿，所以没抓到。

### 1.2 修复（`e11ee8d`）

1. `TrafficRenderPool.ModelYawDegrees` 默认改 **0**（保留 export），注释改成"SCS 模型 -Z 车头、渲染根 -Z 前向"；
2. 车轮挂点 `WheelsRoot` 绕 Y 转 180°，保持资产库车辆空间坐标（+Z 前、-X 右），前轮落在车头侧；
3. `TrafficIntegrationTest` 改用**车身局部 -Z** 对车道前向断言，并新增"视觉前向 · 帧间位移方向"相关断言：
   66 checks，最大朝向误差 0.044°、最小运动点积 0.9998（若倒开会是 ≈-1）；
4. 非 headless 重拍 `artifacts/traffic-integration-anchor.png` / `traffic-integration-anchor-closeup.png`
   （2026-10-25 09:28，车头格栅朝行驶方向、前轮在车头侧）。

## 2. 无信号路口无故停车

### 2.1 根因（已核实）

烘焙车道图**没有信号相位数据**（`lightTime` 语义未取证、`Signals` 输入为空），而 `JunctionArbiter` 是设计稿
第一版的**整路口单 holder 互斥**（车尾完全离开才释放）→ 全图 308 个路口都等价于 all-way stop，车流在路口
走走停停。设计稿 §5.4 本意就是"先保守互斥打通原型，再细分不冲突通道"。

### 2.2 修复

- `4c99fa6`（起点）：每路口**多 holder**（上限 8），按 requestTick/Id 确定性排序，冲突才拒绝；新增
  `JunctionConflicts` 冲突矩阵（每个入口运动在路口内的可达 lane 集/出口集；共享 lane 或出口（合流）算冲突；
  数据不足保守判冲突）；denial 按原因拆分；整路口互斥保留为 `WholeJunctionMutex=true` A/B。
- `30ef554`（关键调优）：冲突判据从旧车道宽公式 `(w_i+w_j)/2*0.9`（3.5 m 车道 ≈3.15 m + 0.5 m 余量，会把
  同 prefab 内大量平行但可并行的 connector 判冲突）改为**固定净距 2.0 m**（≈1.9 m 车身宽）；冲突对比例
  **69.5% → 34.4%**、`busyDenials=0`（8 holder 上限从未打满）。本图 1.0 / 1.5 / 2.0 m 三档生成完全相同的
  冲突表，2.0 m 既不保守也不放水。
- `cbe18c4`（生产侧）：`TrafficDirector` 先加载资产库、再按**车队最宽车体**推导冲突净距（fire_dep 2.71 m
  → 2.81 m，夹 [2,3] m）；生成车道表与候选检查排除路口内部 lane（`LaneJunction >= 0`），避免在路口中间
  凭空生成；bench A/B `--avoid-junction-spawns`：N=500 stopped 7.4% → 5.2%。
- 语义确认：**没有信号相位数据时，路口按轨迹冲突让行，不是 all-way stop**；有 `Signals` 输入的路口仍整路口红灯。

### 2.3 效果（真实图，20 min / 36000 tick）

| N | stopped% 修前（整路口互斥） | stopped% 修后 | mean m/s | p95 w4 | overlap | hash 一致 |
|---:|---:|---:|---:|---:|---:|---|
| 200 | 15.5 | **0.0** | 13.25 | 0.064 ms | 0 | 是 |
| 500 | 36.2 | **7.4** | 7.91 | 0.131 ms | 0 | 是 |
| 1000 | 50.6 | **21.7** | 6.03 | 0.224 ms | 0 | 是 |

- 生产视窗内（`--directorpolicy`，cap 120/200/500）：stopped **14.0–14.3% → 7.3 / 7.4 / 7.6%**，视窗均速 ≈10.5 m/s，
  视窗内约 30 辆，combined p95 0.111 / 0.036 / 0.035 ms。
- 停驶构成（N=1000）：holder 0.1% / waitingPermit 4.6% / **downstreamQueue 9.3%** → 剩余主要成本是下游排队
  （密度 + 默认后继路由），不是路口许可；继续细分冲突收益 <5%。出口容量 denial 占 11%，是防 block-the-box
  的应有行为。
- 全部配置跨 worker（1/2/4）hash 逐 N 全等；build+SoA 180.3 ms；tick p95 有 15× 余量。

## 3. AI 车高模没有车轮（同日追加）

### 3.1 现象与根因

高模（`<name>.pmd`）**只含车身**（最低顶点比原点高 0.12–0.45 m，即轮腔是空的），轮子是独立的
`/vehicle/wheel/<idx>/wheel.pmd`，由 `!desc.sii` 的 `wheel_f`/`wheel_r` 指定。资产库与渲染池其实一直在
按 desc 加载轮子，但渲染池把轮子原型设为 `Visible=false`（只当模板用），而 `Node.Duplicate()` **会复制
Visible** → 每辆车复制出来的 4 个轮子全部不可见。节点计数、贴地/朝向断言都正常，只有肉眼看才会发现
"高模车没有轮子"。此外 LOD `lod.pmd` 在 **18/19 款**车里把轮子烘进了网格（`mustang` 例外），
修好可见性后若不分档位显示，中档 LOD 车会变成 8 个轮子。

### 3.2 修复

- 新增 `src/traffic/TrafficWheelVisuals.cs`：按（轮模型 + 左右）缓存原型，每车 `Duplicate` 4 个
  （左前/右前/左后/右后），**显式 `Visible=true`**，右侧镜像 180°；挂点取资产库车辆空间坐标，
  经绕 Y 180° 的 `Wheels` 父节点换到渲染根空间（根 -Z 前）。
- **轮位改由 PMG 内的标记点（wheel locator）决定**，不再用"车长/车宽百分比"推算：
  每个轮子是一个匿名 locator（`rotation=(0.707,0,±0.707,0)`、`position` 即轮心），模型空间车头 -Z，
  转车辆空间时 x/z 取反；19/19 款车都有正好 4 个（`ambulance` 另有两个匿名后门标记，按 rotation 过滤）。
  `TrafficAssetLibrary.ReadWheelMarkerPositions` 提取后填 `FrontAxleLeft/Right`、`RearAxleLeft/Right`
  （`AxlePositionsAreDefaults=false`）；只有 mod 车没有标记点时才退回默认值。
- 资产库新增 `TrafficModelInfo.LowIncludesWheels`：由高/低模最低顶点差判定（低模落到地面 = 自带轮子）。
- 渲染池：轮子改为**进入近档时懒挂载**；显示高模时显示轮子，显示自带轮子的 LOD 时隐藏
  （`ForceNearTier` 仅供取证截图强制近档）。顺带修 `Release` 归零档位计数（`Near/Mid/Hidden` 会滞留）。
- 资产预览 `TrafficAssetTest` 走同一条车轮加载路径（预览图不再是无轮车），并新增断言：
  高模最低点 >0.06 m、轮模型原点 = 轮毂中心、18/19 LOD 自带轮子、每车预览挂上轮子、
  轮位来自 PMG 标记点（前轴在车头侧、轮距/轴距合理、标记高度与轮半径匹配）；
  `BUSDRIVER_ASSET_FOCUS=<n>` + `BUSDRIVER_ASSET_SIDE=1` 可拍单车侧视检查轮位。
- **轮子内外侧修正**：共享轮模型的轮辋/外侧面在模型空间朝 **+X**（用 LOD 自带烘进网格的轮子做对照核实：
  从车外看应看到轮辋辐条而不是轮毂/轮轴那半边）。`Wheels` 父节点绕 Y 180° 已把 X 翻一次，所以落在渲染根
  +X 侧（物理右侧、资产表 `Left` 项）的轮子还要自己再转 180°；漏掉这步会让两侧都把轮轴那半边朝外
  （2026-10-25 用户实测反馈后修正）。集成测试新增 `wrongFacing=0` 断言：每个轮子节点的世界 +X 轴与车外方向点积 >0.9。
- 集成测试新增车轮硬指标（总 **86 checks**）：近档每车 4 轮可见、轮底贴地 ≤0.06 m、前轮在车头侧、
  轮距/轴距与资产库标记点一致、`defaultAxles=0`（轮位非默认）、轮辋朝外（`wrongFacing=0`）、
  车轮滚动（转角=位移/半径、方向、角速度轴）、LOD 车隐藏额外轮子；
  `BUSDRIVER_TRAFFIC_CAPTURE_NEAR=1` 强制近档截图（默认车流在 170–220 m 只显示 LOD）。

### 3.4 车轮随车速滚动（同日追加）

- **实现**：`TrafficRenderPool._Process` 用"本帧插值位移沿车头方向的分量 s"推进转角 **θ = s / r**
  （前/后轴各自半径），所以倒车/被推着走方向自动正确，且与可见位移严格一致；前进时 θ 在 `Wheels` holder
  的局部 +X 上为正（渲染根 -X = 物理左，对应"轮子顶部朝车头滚"）。角度 wrap 到 [0, 2π) 防长跑浮点漂移。
- **性能**（用户要求不能为观感损失性能）：只在**近档轮子可见**时计算——每车每帧最多 2 个四元数
  （前/后轴）+ 4 次节点旋转赋值、零分配；中/远档（LOD 自带轮子）只多一次 null/Visible 检查，成本为 0；
  低速（<0.1 mm/帧）与瞬移（>1.5 m/帧，回收复用/事故接管）不推进。实测 render update p95：
  加滚动前 0.032–0.034 ms → 加滚动后 **0.054 ms**（强制近档 12 辆车、48 个轮节点同时转），约 60 fps 帧预算 0.1%。
  `WheelSpinNodeUpdates` 暴露每帧实际更新的轮节点数（中远档为 0）。
- **验证**：集成测试新增 3 类断言（每阶段）：转角增量=位移/半径（误差 ≤0.3 rad）、方向与前进一致、
  世界旋转差算出的角速度轴指向渲染根 -X（防旋转轴装反）；`TrafficIntegrationTest PASS 86 checks`。

### 3.5 验证

- `TrafficAssetTest` PASS（19 款；LOD 自带轮子 18/19；预览轮子原型 16、错误 0；**19/19 款轮位来自 PMG 标记点**，
  轮距 1.34–2.12 m、轴距 2.44–4.99 m、标记高度与轮半径差 <0.015 m）。
- `TrafficIntegrationTest` PASS **86 checks**（headless 与窗口模式各一次；spawn 阶段 12 辆近档车
  4 轮可见、轮底偏差 0.000 m、`wrongEnd=0 wrongTrack=0 defaultAxles=0 wrongFacing=0`、
  `spin wrongDir=0 wrongMag=0 wrongAxis=0`；重生成 6 辆同样通过）。
- 截图更新：`artifacts/traffic-assets-preview.png`（19 款高模带轮）、
  `artifacts/traffic-integration-anchor.png` / `-closeup.png`（强制近档实机取景）。
- 轮半径取共享轮模型实测（0.30–0.50 m）；质量/惯量仍是项目默认值（`base` 无该数据）。

## 4. 已知限制 / 后续

- **无信号相位数据**：冲突表按"入场运动的整条可达集"判冲突（保守）；有真实信号数据后应改为相位 + 冲突矩阵
  联合判定，并做 lane 级通行权细化。
- **剩余拥堵不在路口许可**：改善手段是 TrafficDirector 的按目的地路由均衡/生成配额，不是继续细分冲突。
- MapTest / MapDriveTest 默认带调试车流（`BUSDRIVER_TRAFFIC=0` 关、`BUSDRIVER_TRAFFIC_MAX=<n>` 限车、
  `BUSDRIVER_TRAFFIC_NEAR=1` 近距生成、`BUSDRIVER_BENCH=1` 休眠）。

## 5. 收尾验证（2026-10-25，Lead 复跑，全部 PASS）

| 门禁 | 结果 |
|---|---|
| `dotnet build "Bus Driver.csproj"` / `BusDriver.Smoke -c Release` | 0 错误 |
| `--traffic-sim-tests` | **109/109** checks |
| `--traffic-graph-tests` | 93/93 checks |
| `--realmabench`（N=200/500/1000 × w=1/2/4） | 四门禁 PASS：build+SoA 180.3 ms、N=500 w4 p95 0.131 ms、overlap 0、hash 全等 |
| `--directorpolicy`（cap 120/200/500 × w=1/4） | combined p95 最差 0.113 ms，视窗 stopped 7.3–7.6% |
| `TrafficIntegrationTest`（headless） | PASS，86 checks（含朝向/行进方向/车轮/轮位标记/轮辋朝向/车轮滚动断言） |
| `TrafficPhysicsBridgeTest` / `TrafficPhysicsRealMapTest` | PASS，55 / 36 checks |
| `TrafficChunkBridgeTest` / `TrafficAssetTest` | PASS，37 checks / PASS（19 款；LOD 自带轮子 18/19） |
| `VehicleDynamicsTest` / `VehicleSystemsTest` | PASS 8/8；PASS 40 项 |
| `BUSDRIVER_MAP_STREAM_TEST=1 MapDriveTest` | MapStreamTest PASS |

## 6. 复现命令

```powershell
cd D:\Code\Godot\bus-driver
dotnet build "Bus Driver.csproj"
dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release
dotnet run --project tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release -- --traffic-sim-tests
dotnet run --project tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release -- --realmabench --vehicles 200,500,1000 --workers 1,4 --ticks 36000 --warmup 300 --out bench-output/real-map-bench
dotnet run --project tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release -- --directorpolicy --policies 120,200,500 --workers 1,4 --ticks 36000 --warmup 1200 --out bench-output/director-policy
$G='D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe'
& $G --path . --headless --fixed-fps 60 scenes/dev/TrafficIntegrationTest.tscn
& $G --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn
& $G --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn
$env:BUSDRIVER_MAP_STREAM_TEST='1'; & $G --path . --headless --fixed-fps 60 scenes/dev/MapDriveTest.tscn
```
