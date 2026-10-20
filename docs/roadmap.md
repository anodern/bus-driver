# Bus Driver (Godot) 开发路线图

> 个人学习项目 · 计划 GPL 开源  
> 技术栈：Godot 4.6 + C# + Jolt Physics  
> 更新日期：2026-10-20

---

## 1. 项目愿景

在游戏目录放置原版数据包后，无需手工配置即可启动，完成与 **Bus Driver (2007) 原版** 等价的巴士运营玩法（含公交线与监狱线），并在画质与操控上提供现代化增强。

### 1.1 北极星目标

| 维度 | 目标 |
|------|------|
| **数据** | 调试阶段使用解压 `base/` 目录；正式版支持 `base.scs` 单文件挂载 + 模组 `.scs` 覆盖 |
| **玩法** | 任务流程、停靠、上下客、评分、准点规则与原版一致 |
| **画面** | 默认现代化 PBR；原版画风作为可切换选项 |
| **UI** | 保留原版信息架构与布局逻辑，用 Godot Control 现代化呈现 |
| **镜头** | 各视角位置/FOV 与原版一致（数据来自 SII `actor_*_camera`） |
| **音频** | 原版音效为基准，扩展空间混响、音量分层等现代功能 |
| **输入** | 键盘/手柄首发；为方向盘、踏板、H 档等外设预留接口 |
| **平台** | 基于 Godot 多平台导出（Windows 优先验证） |

### 1.2 里程碑验收标准

| 里程碑 | 名称 | 验收标准 | 当前状态（2026-10-20） |
|--------|------|----------|------------------------|
| **M0** | 工程就绪 | VFS 挂载 `base/`；headless 烟雾测试通过 | **代码完成、验收 0/7**：`base/` 零配置挂载；`dotnet run --project tools/BusDriver.Smoke` 10/10 PASS（≈1.3 s）；`parity-checklist` 七项待正式勾选 |
| **M1** | 世界可视 | 指定地图全部 Origin 渲染；无明显空洞；可自由浏览 | **进行中、验收 1/25**：13 类 Origin handler、道路/地形/碰撞/标线、Building、BusStop、Prefab PMD、Mover 与 `.pma` 动画、sign、植被、材质 16 族、天空三档、夜灯均已实现；剩余缺口见 §2.2 / §2.3 |
| **M2** | 可驾驶 | SII 车辆在真实道路碰撞上行驶；多视角镜头与原版一致 | **功能层大部分完成、验收 11/26**（2026-10-20）：输入抽象 + Simulation-first 驾驶系统（载荷敏感轮胎/松弛、液力变矩器+自动换挡、气压制动+ABS/ASR/缓速器、转向手感）、车门/雨刷/灯光状态机、仪表 HUD；无头回归 `VehicleDynamicsTest` 8/8 + `VehicleSystemsTest` 31/31 PASS。**按用户要求不再以原版糟糕手感为对等目标**；剩余：后视镜、手柄实物验收、相机叠比、上下坡断言、Classic 手感开关 |
| **M3** | 单任务可玩 | 任选一条公交线：选关 → 发车 → 停靠 → 上下客 → 评分 | **未开始（0 行玩法代码、验收 0/21）**：`src/game/`、`src/ui/`、`src/core/game/` 均不存在；任务/评分/时刻表 recon 已够开第一条线（见 §5 Phase 3） |
| **M4** | 全内容 | 全部公交任务 + 监狱线；主菜单到结算完整闭环 | 未开始（验收 0/24，依赖 M3） |
| **M5** | 增强版 | PBR/操控/UI/音频增强可切换；不破坏 M4 玩法对等 | 未开始（验收 0/16）；其中材质/天空/夜灯增强已提前落地 |
| **M6** | 原版工具与持久化 | 反引号调试控制台可用；地图可加载/编辑/保存/导入（MBD 往返保真、原版可再打开）；任务结果/高分/进度存档跨重启保留；设置与按键绑定持久化 | **未开始（验收 0/16，见 Phase 7）**；原版资产与关键行为已取证：`base/ui/editor/*`、`base/system/console/console.sii`、exe `.rdata` 编辑器/控制台字符串与默认绑定、`/home/config.cfg`、`/home/save/` |

### 1.3 非目标（现阶段）

- 车辆编辑器（**地图编辑器已于 2026-10-20 移出非目标，排入 Phase 7.3**）
- 联网多人
- OMSI 移植内容
- 像素级复刻原版 UI 贴图（用现代化布局替代）

### 1.4 法律与分发

- 本仓库**不包含** SCS 商业资产；用户自行提供合法获得的 `base` 数据
- 开源协议：**GPL**
- 分发时仅发布引擎代码，不捆绑 `base` / `base.scs`

---

## 2. 现状评估

> **状态快照（2026-10-20，工作区未提交）**
>
> - **M0 代码完成、验收 0/7**：VFS + headless smoke；`dotnet build "Bus Driver.csproj"` 0 error；`dotnet run --project tools/BusDriver.Smoke` 10/10 PASS（≈1.6 s，含编译）。
> - **M1 代码约 80%、验收 1/25**：13 类 Origin handler、道路/地形/碰撞/标线、Building、BusStop、Prefab PMD、Mover 运动与 `.pma` 真动画、sign 三类来源与出生睡眠、植被全图 14,575 实例、材质 16 族、天空三档、夜灯均已实现。主要缺口：PDD 逐车道网格（现有简化 debug 实现默认关闭）、路口接缝碰撞/高度未断言、`Mission.sun_idx/sky_idx` 未接线、Classic/ORM 近似、植被与原版逐点对照未做。
> - **M2 功能层大部分完成、验收 11/26**：2026-10-20 落地 **Simulation-first 驾驶系统**——`IVehicleInputSource`（键盘/手柄/脚本/方向盘预留）、载荷敏感轮胎 + 侧向松弛 + 滚动阻力、液力变矩器 + 油门相关自动换挡、bar 级气压制动 + 逐轮 ABS/ASR + 多挡缓速器、非线性速度敏感转向 + FFB 预留；车门/雨刷/灯光状态机 + `VehicleDashboardHud` 仪表；无头验收 `VehicleDynamicsTest` 8/8、`VehicleSystemsTest` 31/31 PASS。剩余：后视镜、手柄实物验收、相机叠比、上下坡断言、Classic 手感开关。
> - **M3 未开始（0 行玩法代码）、验收 0/21**：`src/game/`、`src/ui/`、`src/core/game/` 不存在，无 `MissionController`；任务字段、时刻表、准点评分、评分事件号等 recon 结论已足够支撑 bus_lane MVP。
> - **最近工作（2026-10-20 22:00–22:40）**：Simulation-first 驾驶系统落地；顺带修复 4 个真实 bug——整车阻尼与项目默认叠加把极速锁在 ~30 km/h、`WheelController` 转向符号反转（按 D 左转）、防倾杆符号相反（加硬反而更倾）、代码巴士悬架几何与车身原点不自洽（轮子悬空）。
> - **验收口径**：`parity-checklist.md` 的 ☐ 表示"尚未对照原版正式验收"，与"是否已实现"分开记录；当前 135 项中 M1-16、M2 11 项（M2-01/02/05/11/12/14/20/21/22/24/40/42/43 中的 ☑）已勾选。
>
> 详见各专题文档与 §2.5「最近工作与验证入口」；驾驶系统细节见 [driving-simulation.md](driving-simulation.md)。

### 2.1 已实现

| 模块 | 路径 | 状态 |
|------|------|------|
| VFS 挂载（目录 / ZIP `.scs` / mod 覆盖） | `src/core/vfs/`、`GamePaths` | 完整（见 `vfs.md`） |
| Headless / Godot 烟雾测试 | `FsSmokeRunner`、`FsSmokeTest` | 完整 |
| PMD/PMG/PMC/MAT/DDS/TOBJ 解析 | `src/core/fs/` | 完整 |
| SiiNunit（40+ Unit 数据类） | `src/core/fs/SiiNunit.cs` | 完整 |
| MBD 二进制解析 | `src/core/fs/MbdFile.cs` | 完整 |
| 分块流式加载 + Origin Handler（原版共 13 种类型） | `src/world/WorldChunkManager.cs` | 完整（13 个 Handler，含 `0x05 mission_point`；`MapDriveTest` 默认按范围流式加载 512/768 m，全图模式 `BUSDRIVER_MAP_LOAD_ALL=1`；见 `world-pipeline.md`） |
| 道路/路肩/人行道/护栏贝塞尔网格 | `src/roads/RoadMeshGenerator.cs` | 完整 |
| 道路/路口植被（`vegetation.def` scheme + 25×25 模板 + billboard） | `VegetationDefLoader`、`VegetationPlanner`、`VegetationRenderer` | 可用（545 生成侧 ≈14.6k 实例；假阴影 overlay；见 `vegetation-generation.md`） |
| 道路标线（`road.def` + atlas UV） | `RoadDefLoader`、`RoadLineUvMapper` | 完整 |
| 道路物理碰撞 | `RoadCollisionBuilder` | 完整（road / terrain 层） |
| 道路附属 sign（显式记录 + 路侧自动行 + 随机街具） | `SignPlacement`、`SignSpawner`、`SignOverlay`、`RoadSideSigns`、`RoadRandomSigns` | 可用（890 显式 + 2332 自动 + 66 随机街具；fall 为刚体；见 `sign-generation.md`） |
| 地图 Model / Prefab 实例化 | `MbdModelSpawner`、`PrefabSpawner` | 完整 |
| Building 沿边生成 | `BuildingSpawner`、`building.def` | 可用（见 `building-generation.md`） |
| BusStop 触发区 | `BusStopZone`、`BusStopOriginHandler` | 可用 |
| 材质 Modern PBR | `MatMaterialFactory`、`MaterialConverter`、`shaders/materials/*.gdshader` | 可用（16 族；`world_pbr.gdshader` 已无引用） |
| 天空三档 `original` / `godot` / `hybrid` | `SkyboxController`、`shaders/sky/` | 可用（默认 hybrid，见 `skybox-status.md`） |
| 夜间路灯、灯晕与灯贴花、车辆大灯 | `NightLighting`、`SignSpawner`、`VehicleLights` | 可用（近似参数，见 `night-lighting-status.md`） |
| 自定义车辆物理 + SII 桥接 | `src/vehicle/` | 成熟（见 `vehicle-physics.md`） |
| SII 整车加载（PMG 视觉 + PMC 碰撞） | `VehicleLoader` | 可用 |
| 多视角相机 + SII 视角 | `src/vehicle/camera/` | 可用 |
| 输入抽象 + 离散驾驶命令 | `src/vehicle/input/` | 完整（`IVehicleInputSource`、键盘+手柄/脚本/方向盘预留、`VehicleCommandState`） |
| 真实驾驶系统（Simulation-first） | `physics/{wheel,powertrain,brakes,aids}` + `config/{TireModel,BrakeSystem,DrivingAids}Preset` | 可用（载荷敏感轮胎+松弛+滚动阻力、液力变矩器+油门相关自动换挡、气压制动+逐轮 ABS/ASR/多挡缓速器；见 `driving-simulation.md`） |
| 车辆功能状态机 | `src/vehicle/systems/` | 完整（车门联锁+PMA、雨刮、大灯/转向灯/双闪/刹车灯/倒车灯） |
| 仪表 HUD | `src/vehicle/ui/` | 可用（速度/转速/挡位/气压/缓速器/ABS/ASR/车门/灯光；MapDriveTest 等已挂载） |
| 无头车辆回归 | `VehicleDynamicsTest` / `VehicleSystemsTest` | **8/8 + 31/31 PASS**（`--headless --fixed-fps 60`） |
| PDD 数据解析；简化程序化路面 | `src/core/fs/PddFile.cs`、`src/world/PrefabMeshBuilder.cs` | PDD 全量解析；几何仅有默认关闭的 7 m 条带 debug 实现 |

### 2.2 部分实现

| 项 | 现状 | 阻塞 |
|----|------|------|
| Prefab / PDD | `PrefabSpawner` 已实例化 `prefab.def` 中的 PMD（路口路面/标线来自模板 PMD，含碰撞） | PDD 仅 7 m 平条带 debug 实现（`BUSDRIVER_PDD_ROADS=1` 默认关）；逐车道/profile 网格与车道拓扑未移植，车道拓扑未接 AI/导航 |
| 道路附属 sign 高级行为 | 模型/文本板/灯贴花/`.pmc` 碰撞/`fall` 刚体/出生睡眠/`short` 剔除/随机街具已实现（`SignPhysicsTest` + `SignIdleAudit` 无头回归，全图 2,898 个 fall 刚体零漂移） | 物理质量与低重心为近似值；随机街具 PRNG 序列与原版不同（同分布）；灯贴花投影盒精确系数未确认；见 `sign-generation.md` §9 |
| Building | 三种生成模式已实现 | 需 `building.def`；`seed`/`distance`/`adds[]` 未用 |
| AnimatedModel | **已实现**：PMG bind 表 + CPU 线性混合蒙皮（每 mesh 一个实例、跨组三角形只画一次）+ `.pma` 逐骨轨道 | frame-0 装配误差 ≤ 3.8e-6 模型单位；修复 mesh AABB 后目视验证（旋翼/吊车/招牌/旗子可见）；详见 `world-pipeline.md` |
| Mover | **已实现**：`MoverDefLoader` + `MoverPath` + 模型/动画装配，沿 MBD 节点路径运动 | Hermite 切线、`BounceAtEnd` 往返、`delay`、`FollowDir` 使模型 -Z 对准行进方向；静止 mover 停首节点；多区块归属+引用计数；bus1 26 个（7 往返 / 14 静止）；剩余：声音未接 |
| City / QuestPoint / NoWeather | 写入 `WorldRegistry` | 无几何，供后续任务/UI |
| CutPlane | 调试可视化 | **语义已确认：不是渲染剔除平面**，而是「由节点对定义、注册进场景空间索引的区域 cutter」；原版裁剪按区域侧判定；运行时消费者未实现 |
| 材质 Classic 模式 | `StandardMaterial3D` 启发式分支已有 | 仅环境变量 `BUSDRIVER_GRAPHICS_PROFILE=classic` 切换；无 Options UI；ORM/透明多 pass 为近似 |
| 昼夜 / 天空 | 天空三档、夜灯、日/夜预设均已实现 | `Mission.sun_idx` / `sky_idx` 尚无消费者（`EnvironmentLighting.Apply` API 就绪，仅 dev 场景用环境变量调用）；运行中切昼夜不刷新已生成灯/decal |
| UI | SII Unit 已解析 | Godot 渲染器未建（`src/ui/` 不存在） |
| 任务 | `Mission` 数据已解析 | 控制器未实现（`src/game/`、`src/core/game/` 不存在） |
| 地图性能 | 分块异步加载可用；全图静止基线白天 92.3 fps / 夜间 66.0 fps（出生点） | 无 mesh LOD / 静态合并；行驶中 chunk 流 hitch 未测（见 `performance-benchmark.md`） |

### 2.3 未实现

- HashFS `.scs`（需 `scs_extractor` 解压至 `base/`，见 `vfs.md`）
- PDD 逐车道/profile 网格与车道拓扑（现有 `PrefabMeshBuilder` 仅为 7 m 平条带 debug 实现，默认关闭；路口路面短期依赖 Prefab PMD）
- 任务状态机（`bus_lane_mission_ctrl` / `prison_mission_ctrl`）：`src/game/`、`src/core/game/` 均为空（0 行实现）
- 站点/乘客/评分运行时（recon 已就绪：任务字段/时刻表/准点评分/评分事件号，见 `busdriver-exe-recon.md`、`scoring-events-exe-recon.md`）
- AI 交通
- 音频系统（含 Mover 声音）
- 后视镜（M2-23）
- 方向盘设备后端（`WheelInputSource` 接口/FFB 已预留，未接 HID/DirectInput）
- Classic/原版手感开关（当前 Simulation-first 为默认，见 `driving-simulation.md` §11）
- `src/ui/` 界面层（不存在；`OptionsMenu` 等仅有 SII 数据类）
- GPL LICENSE、发布打包（`THIRD_PARTY.md` 已有）
- **原版地图编辑器**（2026-10-20 追加，Phase 7.3；原版 UI/资源/快捷键/文件格式已取证，见 §2.6）
- **反引号调试控制台**（Phase 7.0；原版 `grave` → `ui t console:system_02`，见 §2.6）
- **任务结果/高分/进度存档**（Phase 7.1；`save_meta_data` / `high_score_data` / `finished_missions`，见 §2.6）
- **设置与按键绑定持久化**（Phase 7.2；`/home/config.cfg` 与 `bind_*`，见 §2.6）

### 2.4 可移植资产（Unity 旧工程）

| 来源 | 内容 | 优先级 |
|------|------|--------|
| Unity `Assets/Scripts/fs` | 已移植至 `src/core/fs` | — |
| Unity PDD 逻辑 | 路口/预制体几何生成 | **P0**（简化条带版已移植；逐车道/profile 待补） |
| Unity UI 逻辑 | SII UI → 控件映射参考 | **P1** |
| Unity 任务逻辑 | 无 | 需从零设计 |

### 2.5 最近工作与验证入口（2026-10-20）

- **Simulation-first 驾驶系统落地（2026-10-20 22:00–22:40，本轮最大变更）**：
  - 输入：`IVehicleInputSource`（键盘+手柄模拟轴 / `ScriptedInputSource` / `WheelInputSource` 预留）、
    `VehicleCommandState`（车门/灯光/雨刷/转向灯/缓速器/驻车），project.godot 新增 10 组动作。
  - 物理：载荷敏感轮胎 μ(Fz)、侧向/纵向松弛长度、载荷×车速滚动阻力、SII Pacejka 重标定；非线性速度敏感
    转向 + 速率限制 + 回正 + FFB 自回正力矩；液力变矩器（失速比 2.2/容量因子/锁止）+ 油门相关自动换挡
    （kickdown/坡度迟滞/双向防抖）；bar 级气压制动 + 载荷感知分配 + 驻车弹簧；逐轮 ABS + ASR + 多挡缓速器。
  - 功能：车门状态机 + 联锁（停稳+手刹才能开、开门不能起步）+ PMA 动画；雨刮四档；大灯三档/转向灯/双闪/
    刹车灯/倒车灯；`VehicleDashboardHud` 仪表。
  - **顺带修复 4 个真实 bug**：① `LinearDamp` 与项目默认 0.1 叠加把极速锁在 ~30 km/h（`DampMode.Replace`）；
    ② `WheelController` 转向符号反转（+Z 前向系里按 D 左转）；③ 防倾杆符号相反（加硬反而更侧倾）；
    ④ `CityBus2Axle` MountHeight/质心/碰撞盒与车身原点不自洽（轮子悬空、箱体滑行）。
  - **验证**：`VehicleDynamicsTest` T1–T8 **8/8 PASS**、`VehicleSystemsTest` **31/31 PASS**、MapDriveTest
    headless 加载无车辆相关 ERROR、1600×900 仪表截图确认。详见
    [driving-simulation.md](driving-simulation.md) §9–§10。
- **MapDriveTest 改为按范围流式加载（2026-10-20 追加）**：默认只加载跟随相机 512 m 内的区块、768 m 外卸载，
  不再一次性生成全图（485 chunks / 6448 origins）→ 默认约 **9 chunks / 75 origins**；出生点区块预加载完成后
  才生成车辆（并对地面做射线落位），全图模式保留（`BUSDRIVER_MAP_LOAD_ALL=1`，`BUSDRIVER_BENCH=1` 自动全图）。
  新增 `WorldChunkManager.StreamingEnabled/IsPositionLoaded/HasChunkAt/TotalChunkCount/SetStreamingCamera`
  小 API；`BUSDRIVER_MAP_STREAM_TEST=1` 无头自检（初始范围 → 传送到地图内 1.28 km 外 → 旧区块卸载、新区块加载）
  实测 **MapStreamTest PASS**（9→12 chunks，spawn chunk unloaded=True）。
- **路口 4174 发黑已修复**：`WorldLoadTest` 在 `bus1` origin 4174（prefab #3 / look 3）曾出现交叉口整块近黑；mesh dump 定位到 `prefab_4174_3` 的 `line_white_cross` decal 面 16 个顶点色全黑（其它面为 0.498 中灰），`pbr_decal_over` 乘 `2×COLOR` 后整块变黑。`e944e82 fix(loaders)` 把路面标线 decal 的**未绘制顶点色改白**；同批 `5e7ce24`（材质高光/环境反射按基础贴图 alpha 遮罩）、`fcfd5a2`（`BUSDRIVER_DEBUG_MESH_AT` mesh dump 探针转正）。
- **健康基线（本轮实测）**：`dotnet build "Bus Driver.csproj"` 0 error；`dotnet run --project tools/BusDriver.Smoke` 10/10 PASS（exit 0）；`VehicleDynamicsTest` 8/8、`VehicleSystemsTest` 31/31（均 `--headless --fixed-fps 60`，exit 0）；17 个 `scenes/dev/*.tscn`。
- **待办（本轮评估）**：① 同步 `world-pipeline.md` 等仍过时的状态描述（AnimatedModel/Mover/12→13 handler/`world_pbr`）；② M1 清障：路口接缝碰撞专项、固定机位原版对照证据包、`sun_idx/sky_idx` 接线；③ 之后转 Phase 3 垂直切片（`airport1`，先做无头数据管线）；④ 新追加的 Phase 7 建议先落 7.0 调试控制台（见 §2.6 / Phase 7）；⑤ 车辆剩余：后视镜、手柄实物/方向盘后端、相机叠比、上下坡断言。

### 2.6 新增需求：原版工具与持久化（2026-10-20 追加）

> 用户要求补齐 4 项原版外围能力，排期见 §5 Phase 7，验收项见 `parity-checklist.md` M6。

| # | 需求 | 原版证据（本轮取证） | 现状 | 计划 |
|---|------|----------------------|------|------|
| 1 | **地图编辑器**：地图加载 / 编辑 / 保存 / 导入 | 游戏数据自带编辑器 UI 与图标：`base/ui/editor/editorhud.sii`、`editorhelp.sii`、`base/material/editor/*`（指针/节点图标/bcgmap/startpos）；exe `.rdata` 内嵌默认绑定（编辑器 `e/m/d/p/n/c/f/esc/space/s/f1/h/num±/r/i/b/keys/a/f7/g → edit_1..edit_30`）与菜单命令（`New Item`/`Move Item`/`Delete`/`Item Properties`/`Node Properties`/`Import`）；`Map Binary Data Files (*.mbd)` 文件对话框；剪贴板 `/home/~clpbrd.mbd`；10/10 地图尾部 40 B 编辑器标记（3×f32 + `editorheader` + 4×f32） | 未实现 | **Phase 7.3**（6–10 周） |
| 2 | **调试控制台**（反引号） | 默认绑定 `def grave { command:"ui t console:system_02" privileged:1 }`；UI `base/system/console/console.sii`（logview/historyline/version）；历史 `/home/.history.sii`；命令系统含 `map`/`exec`/`bind_cmd`/`bind_imp`/`ui`/`mm_dump` 与 cvar 族（`g_*`/`r_*`/`s_*`/`i_*`/`m_*`） | 未实现 | **Phase 7.0**（3–5 天，建议随 Phase 2 收尾） |
| 3 | **任务结果存档** | `/home/save/` + `/home/save/~index~`；SII unit `save_meta_data(_table)`（`file_name`/`save_name`）、`high_score_data(_table)`、`finished_missions`；`%s/!desc.sii`；repo 已解析 `HighScoreData(Table)`，缺 `SaveMetaData` | 未实现 | **Phase 7.1**（1–2 周，随 Phase 3/4） |
| 4 | **设置等持久化** | `/home/config.cfg`、`/autoexec.cfg`、`/home/.history.sii`；cvar 清单（图形 `r_mode/r_fullscreen/r_msaa/r_vsync/r_texture_detail/r_anisotropy_factor/r_gamma`、音频 `s_*_volume/s_*_enabled`、输入 `i_joystick*/i_deadzone/i_force_gain/g_joy_*`、玩法 `g_lang/g_quality/g_reflection/g_clock_24/g_show_map/g_flyspeed`）；`[inp] Cannot save/read game bindings` | 未实现 | **Phase 7.2**（3–5 天，随 Phase 4 Options UI） |

---

## 3. 架构与工程规范

### 3.1 分层架构

```
┌──────────────────────────────────────────────┐
│  Game Layer                                   │
│  missions, passengers, scoring, traffic       │  src/game/
├──────────────────────────────────────────────┤
│  Godot Runtime                                │
│  loaders, world, vehicle, ui, audio           │  src/ (loaders, vehicle, roads, …)
├──────────────────────────────────────────────┤
│  Core FS（引擎无关）                           │
│  parsers, units, defs                         │  src/core/fs/
├──────────────────────────────────────────────┤
│  VFS                                          │
│  base/ · base.scs · mod.scs 挂载与覆盖        │  src/core/vfs/
└──────────────────────────────────────────────┘
```

**强制规则：**

1. `src/core/**` 不得 `using Godot`（支持 headless 测试）
2. 所有资源路径经 `IVirtualFileSystem`，禁止散落 `File.ReadAllBytes`
3. 数据（SII/MBD）与表现（Node3D/Control）严格分离
4. 车辆局部坐标：**+Z 前、+X 右、+Y 上**（见 `vehicle-physics.md`）
5. 世界坐标转换统一走 `FsVec`
6. 命名空间：`BusDriver.Core.*` / `BusDriver`（Godot）/ `BusDriver.Game`（玩法）

### 3.2 目标目录结构

```
src/
├── core/
│   ├── fs/              # 现有
│   ├── vfs/             # ScsArchive, CompositeFs, ModLoader
│   └── game/            # MissionState, Scoring, Timetable（纯逻辑）
├── loaders/
├── roads/
├── vehicle/
├── world/               # BuildingSpawner, PrefabBuilder, BusStopZone
├── editor/              # 地图编辑器（Phase 7.3：MBD 读写/选择/属性/导入导出）
├── tools/               # 调试控制台（Phase 7.0：命令注册、cvar、历史）
├── ui/                  # MainMenu, GameHud, MissionSelect
│   ├── audio/           # SoundGroupPlayer, EngineAudio
│   ├── input/           # InputDeviceProfile, WheelInput
│   └── game/            # MissionController 节点侧、存档/设置（Phase 7.1/7.2）
├── tests/
docs/
├── roadmap.md           # 本文档
├── parity-checklist.md  # 对等验收清单
├── vehicle-physics.md
├── vfs.md               # Phase 0（已完成）
├── world-pipeline.md    # Phase 1（进行中）
└── building-generation.md
```

### 3.3 渲染与画质策略

| 模式 | 说明 | 默认 |
|------|------|------|
| **Modern (PBR)** | 自定义 shader：albedo + normal + roughness/metal；动态光影 | 是 |
| **Classic** | 贴近原版：`dif_spec` 简单光照、固定昼夜表 | 否 |

选项入口：`OptionsMenu` → `graphics_profile: modern | classic`

### 3.4 输入设备抽象

```csharp
// 目标接口（Phase 2 引入）
public interface IVehicleInputSource {
    VehicleInputState Poll(float delta);
}
// 实现：KeyboardInput, GamepadInput, WheelInput（预留）
```

`VehicleController.ReadPlayerInput` 改为从 `IVehicleInputSource` 读取，支持运行时切换。

### 3.5 测试规范

| 类型 | 入口 | 频率 |
|------|------|------|
| Headless 烟雾 | `FsSmokeRunner` / `dotnet test` | 每次 PR |
| Godot 场景 | `scenes/dev/FsSmokeTest.tscn` 等 | 每周 |
| 对等回归 | `parity-checklist.md` + 原版录像对照 | 每里程碑 |
| 驾驶遥测 | 固定输入序列 → 轨迹 JSON 快照 | M2 起 |

### 3.6 开源与协作（GPL）

- 新增文件头部可选 GPL 版权声明
- 第三方：`SimpleJSON` 等保留原许可说明于 `THIRD_PARTY.md`（后续补充）
- 不接受含原版资产的 PR

---

## 4. 开发节奏说明

- **人力**：个人 + AI Agent，约 **10 小时/周**
- **估算**：下方「周数」为专注工作量，日历时间约 ×1.5（考虑上下文切换与 Agent 往返）
- **策略**：每个 Phase 结束必须有可运行的 dev 场景演示；优先垂直切片（一条线跑通）而非水平铺全

---

## 5. 分阶段路线图

### Phase 0：基础设施与 VFS（约 3–4 周）— **已完成**

**目标**：M0——零配置加载 `base/`，为 `base.scs` 和模组铺路。

| # | 任务 | 交付物 | 状态 |
|---|------|--------|------|
| 0.1 | `IVirtualFileSystem` 接口 | `src/core/vfs/` | ✅ |
| 0.2 | `DirectoryFs` 实现 | 包装现有 `GamePaths` 行为 | ✅ |
| 0.3 | `CompositeFs` 多层挂载 | mod 覆盖 base | ✅ |
| 0.4 | `ScsArchiveFs` 骨架 | ZIP `.scs`；HashFS 留 Phase 5 | ✅ ZIP / ⏳ HashFS |
| 0.5 | 改造所有资源入口 | `SiiNunit`, `MbdFile`, `Cache`, `DefReader` 走 VFS | ✅ |
| 0.6 | 自动发现 | 游戏目录 `base/` 或 `base.scs`；`mods/*.scs` | ✅ |
| 0.7 | 恢复 headless smoke | `dotnet run` 验证 prefab.def + MBD | ✅ |
| 0.8 | 清理遗留 | 移除断引用场景/GDScript 原型 | ⏳ 部分遗留场景仍在 |
| 0.9 | 文档 | `docs/vfs.md`、更新 `README.md` | ✅ |

**验收**：拷贝 `base/` 到可执行文件旁，不设 `BUS_DRIVER_BASE` 即可运行 `FsSmokeTest` 或 `dotnet run --project tools/BusDriver.Smoke`。

---

### Phase 1：世界管线完整性（约 10–14 周）— **进行中（代码约 80%，对等验收 1/25）**

**目标**：M1——完整地图可视化 + 道路可承载车辆。

#### 1.1 PDD / Prefab（Unity 移植）

| # | 任务 | 状态 |
|---|------|------|
| 1.1.1 | 从 Unity 工程提取 PDD 网格生成逻辑 → `PrefabMeshBuilder` | ⏳ 简化版已实现（7 m 平条带 + 节点连接 + 碰撞；`BUSDRIVER_PDD_ROADS=1` 默认关闭）；逐车道/profile 网格未移植 |
| 1.1.2 | `PrefabOriginHandler` 接入 PMD 实例化 | ✅ `PrefabSpawner`（含 PMD 自带碰撞） |
| 1.1.3 | 路口与道路条带衔接 | ⏳ headless 856 组相邻剖面连续；视觉缝隙与碰撞穿越未验证 |

#### 1.2 MBD Origin 全覆盖

| Origin 类型 | 处理 | 状态 |
|-------------|------|------|
| Road | 贝塞尔网格 + 标线 + 碰撞 | ✅ |
| Model | PMD 实例化 | ✅ |
| Prefab | `prefab.def` PMD 放置 | ✅（模板 PMD 自带路面/标线/碰撞；PDD 简化条带默认关） |
| Building | `BuildingSpawner` | ✅（需 `building.def`） |
| BusStop | 模型 + `BusStopZone` Area3D | ✅ |
| MissionModel | 当作 Model + 元数据 | ✅ |
| AnimatedModel | PMG bind 表 + CPU 线性混合蒙皮 + `.pma` 逐骨轨道 | ✅ **已实现并目视验证**：56 B/记录（局部旋转四元数/位移/缩放，通道=PMG 骨骼索引）；每源 mesh 一个 `MeshInstance3D`（跨组三角形只画一次），bind 权重 u8/255；frame-0 装配误差 ≤ 3.8e-6、网格 AABB 修复后截图确认可见 |
| Mover | `MoverDefLoader` + `MoverPath` + 模型/动画装配 | ✅ 按 `moverNum` 实例化（`mover.def` 24 槽 / 12 有模型 / 6 有动画），沿 MBD 节点路径运动（切线 Hermite、`BounceAtEnd`、`delay`、`FollowDir` 使模型 -Z 对准行进方向），并播放对应 `.pma`；`ActiveDay/ActiveNight` 走可注入的 `IsDay`（项目暂无昼夜时钟 → 默认白天）；音频 TODO。验收：26/26 origin 解析到有模型的槽；移动型实测位移非零、静止型 10 s 位移 0；多区块归属 + 引用计数 |
| CutPlane | 调试半透明 box | ⏳（语义已确认：区域 cutter，非渲染裁剪） |
| City / QuestPoint / NoWeather | `WorldRegistry` 注册 | ✅ 无几何 |
| MissionPoint（`0x05`） | `MissionPointOriginHandler` → `WorldRegistry.MissionPoints`（无几何） | ✅ 解析 + Handler + 回归测试 |

`WorldChunkManager` 分块异步加载已替代 `MaxOrigins=300` 限制（`MbdSceneBuilder.MaxOrigins` 已废弃）。

#### 1.3 道路与地形物理

| 项 | 状态 |
|----|------|
| 路面 `StaticBody3D` + `ConcavePolygonShape3D` | ✅ |
| 碰撞层 `road` / `terrain` / `vehicle` / `trigger` | ✅ |
| 车辆 `VehicleGroundMask`（road \| terrain） | ✅ |
| 道路标线（无碰撞条带） | ✅ |
| 道路/路口植被（billboard + 假阴影） | ✅ 实现（全图 14,575 实例，`VegetationAudit` PASS；待原版逐点对照，见 [vegetation-generation.md](vegetation-generation.md)） |
| 路口/接缝碰撞连通性（prefab 路面 ↔ road 路面） | ⏳ 无穿越/高度断言（M2 驾驶前需补，1–3 天） |

#### 1.4 材质与 PBR 管线

| # | 任务 | 状态 |
|---|------|------|
| 1.4.1 | `MatMaterialFactory`：albedo + normal + alpha cutout | ✅ 部分（ORM 近似） |
| 1.4.2 | Modern shader（`shaders/materials/*.gdshader`，16 族） | ✅（`world_pbr.gdshader` 已无引用） |
| 1.4.3 | Classic 分支（`StandardMaterial3D`） | ✅ 启发式；无 UI 切换（仅 `BUSDRIVER_GRAPHICS_PROFILE`） |
| 1.4.4 | `Mission.sun_idx` / `sky_idx` → 昼夜天空 | ⏳ 未接线；天空三档 `SkyboxController` 与夜灯已实现 |
| 1.4.5 | 色彩 / 雾标定 | ✅ AgX + 半雾 555 m 匹配；未做像素级差分 |

**验收**：`bus1.mbd` 全量加载（`MapDriveTest` 全图模式 `BUSDRIVER_MAP_LOAD_ALL=1` / `SpawnAllChunksOnReady`）；`MapDriveTest` 在地图上行驶不坠落；Prefab 路口无明显断裂 — **后两项待正式 parity 勾选**。默认开发场景已改为按范围流式加载（512/768 m），启动与内存开销大幅下降。

---

### Phase 2：车辆、镜头与输入（约 6–8 周）— **物理层就绪，功能层未开始（验收 0/26）**

**目标**：M2——真实巴士可驾，镜头与原版一致。

| # | 任务 | 状态 |
|---|------|------|
| 2.1 | `DriveableVehicleData` 字段全覆盖 | ⏳ 数据类全字段解析；`VehiclePhysicsBridge` 已桥接发动机/变速箱/制动/底盘/Pacejka（含单位标定），质量/轴荷仍用预设 |
| 2.2 | 车门/灯光/雨刷 | ✅ 状态机完成：车门联锁+PMA、雨刮四档、大灯三档/转向灯/双闪/刹车灯/倒车灯；`VehicleSystemsTest` 31 项 PASS |
| 2.3 | 后视镜 | ⏳ 未做 |
| 2.4 | 镜头对等验证 | ⏳ `VehicleMultiViewCamera` 8 模式可用，未与原版叠比 |
| 2.5 | `IVehicleInputSource` | ✅ 键盘+手柄 / 脚本 / 方向盘预留；`GodotVehicleInputSource` 为默认 |
| 2.6 | `WheelInput` 预留 | ✅ `WheelInputSource`（角度→转向、踏板、FFB 扭矩回填、`SteerWheelRangeDegrees`） |
| 2.7 | 操控曲线 | ✅ Simulation-first：非线性速度敏感转向 + 回正/反打 + 载荷敏感轮胎 + 松弛 + 变矩器 + 气压制动 + ABS/ASR |
| 2.8 | 仪表盘 | ✅ `VehicleDashboardHud`（速度/转速/挡位/气压/缓速器/警示灯/车门灯光状态） |
| — | 自定义物理 + `VehicleLoader` + 地图驾驶 | ✅ `MapDriveTest`、`VehicleLoadTest` |
| — | **真实驾驶系统无头验收**（2026-10-20 追加） | ✅ `VehicleDynamicsTest` T1–T8 与 `VehicleSystemsTest` 31 项全 PASS；见 `driving-simulation.md` §9 |

**验收**：3 款车型驾驶手感主观一致；7 种相机视角与原版位置偏差 < 5cm（或 FOV 一致）。
**2026-10-20 偏差说明**：用户明确要求"原版手感糟糕，做成更真实/更有模拟性的驾驶系统"，因此调整验收目标为
**Simulation-first**（物理量可测、辅助可关），M2-10 / M2-44 两项原版对等目标保持未勾选并记录偏差。

---

### Phase 3：游戏核心循环（约 12–16 周）— **未开始（0 行实现）**

**目标**：M3——垂直切片：一条公交线 + 一条监狱线完整可玩。

> **就绪度（2026-10-20）**：`src/game/`、`src/ui/`、`src/core/game/` 均不存在，无 `MissionController`；但任务字段、时刻表结构、准点评分公式、评分事件号映射、到站 6 s 停留等 recon 结论已足够支撑 bus_lane MVP。建议第一切片选 `airport1`（5 站、`bus1` 地图、限时 250+100、tier0/rank2），先做无头数据管线（`--dump-missions` / `--dump-route` + `RouteAssembler`，打通 `node_index ↔ BusStop ↔ 时刻表`），再上运行时控制器；设计见 [vehicle-route-driving-design.md](./vehicle-route-driving-design.md)。

#### 3.1 任务框架

```
MissionController (abstract)
├── BusLaneMissionController   # bus_lane_mission_ctrl
└── PrisonMissionController    # prison_mission_ctrl
```

状态机：

```
Idle → LoadMap → SpawnVehicle → Briefing → EnRoute
  → ApproachStop → Stopped → Boarding → Depart
  → ... → MissionEnd → Score → ReturnMenu
```

#### 3.2 子系统

| 子系统 | 数据源 | 职责 |
|--------|--------|------|
| TimetableEvaluator | `Mission.driving_times`, `bus_stop_times` | 准点/奖金时间 |
| PassengerSystem | `entering_passengers`, `max_leaving_passengers` | 上下客计数与动画 |
| StopDetector | MBD `BusStop` + `BusStopZone` | 停靠判定 |
| ScoringSystem | `HighScoreData` | 罚分/评级 |
| TrafficSpawner | MBD `NoTraffic` 标志 | 基础 AI 车辆 |

#### 3.3 监狱线差异

- 单独梳理 `prison_mission_ctrl` 规则（安检、路线限制等）
- 与公交线共用框架，覆写 `OnStop` / `OnViolation` 钩子

**验收**：各选 1 条公交线 + 1 条监狱线，从头到尾完成，评分与原版规则一致（用原版存档/录像对照）。

---

### Phase 4：UI 与音频（约 8–10 周）

**目标**：M4——主流程无需 dev 场景。

#### 4.1 UI（Godot 重制 + 数据绑定）

| 界面 | SII 数据源 | 策略 |
|------|-----------|------|
| 主菜单 | `MainMenu`, `IntroMenu` | 现代化布局，保留菜单结构 |
| 任务选择 | `MissionSelection` | 绑定 tier/rank/描述 |
| 游戏 HUD | `GameHud` | 速度/时间/下一站/乘客 |
| 地图叠加 | `UiMap` | 线路叠加层 |
| 选项 | `OptionsMenu` | 画质/操控/音频配置 |
| 结算 | `HighScoreDataTable` | 分数与排行 |

从 Unity 旧工程移植 UI 逻辑作为布局与数据绑定参考。

#### 4.2 音频

| 层 | 内容 |
|----|------|
| 基础 | `SoundGroupData` → 引擎/制动/环境/乘客音效 |
| 扩展 | 3D 定位、内外声场切换、音量分组、可选 Reverb |
| 现代 | 动态范围压缩选项、独立通道音量 |

**验收**：启动 → 选关 → 游戏 → 结算 → 返回，全程 UI + 音频；无 dev 场景依赖。

---

### Phase 5：scs 归档、模组与多平台（约 6–8 周）

**目标**：正式数据包形态 + 模组 + 跨平台验证。

| # | 任务 |
|---|------|
| 5.1 | 完整 `ScsArchiveFs`（Zip/HashFS，对齐 SCS 工具链格式） |
| 5.2 | `mods/` 目录扫描，挂载顺序与覆盖规则 |
| 5.3 | 模组清单 UI（可选） |
| 5.4 | Windows / Linux 导出验证 |
| 5.5 | 输入设备在各平台映射表 |
| 5.6 | 性能：地图分块流式 + 静态网格合并 + LOD |

**验收**：仅放 `base.scs` + 可选 `mods/*.scs` 即可运行 M4 全流程。

---

### Phase 6：画质增强与发布准备（约 4–6 周）

**目标**：M5——增强模式值得开启，GPL 发布就绪。

| # | 任务 |
|---|------|
| 6.1 | PBR 全面启用：阴影、SSAO、Bloom、抗锯齿 |
| 6.2 | Classic 模式回归测试 |
| 6.3 | `parity-checklist.md` 全勾 |
| 6.4 | GPL LICENSE + THIRD_PARTY.md + 贡献指南 |
| 6.5 | 发布包：引擎 + 文档，不含 base |

---

### Phase 7：原版工具与持久化（约 10–14 周）— **未开始（2026-10-20 追加）**

**目标**：M6——补齐原版工具链与数据持久化：反引号调试控制台、地图编辑器、任务结果存档、设置持久化。

> **排期建议**：7.0 控制台是编辑器与后续调试的基础设施，建议随 Phase 2 收尾就做；7.1/7.2 分别与 Phase 3（评分/结算）和 Phase 4（Options UI）合并；7.3 编辑器在 M3 垂直切片跑通后启动（可早于 Phase 5/6，或与 Phase 5 并行）。

#### 7.0 调试控制台（反引号键，3–5 天）

| # | 任务 | 说明 |
|---|------|------|
| 7.0.1 | 控制台 UI + 开关 | 反引号（原版 `grave`）切换；移植 `console.sii` 的 logview/historyline/version 布局；`g_console`/`g_minicon` 语义 |
| 7.0.2 | 命令与 cvar 系统 | 命令注册/别名/`exec`/`map`/`ui t`；cvar 读写（`r_*`/`g_*`/`s_*`/`i_*`/`m_*`）；未知命令提示 `[cmd] '%s' - unknown command` |
| 7.0.3 | 历史与补全 | `/home/.history.sii` 持久化；Tab 补全（原版行为待取证，可先做自有） |
| 7.0.4 | 开发扩展命令 | 传送/生成/切太阳天空（对齐已有 `BUSDRIVER_*` 调试开关）/任务跳转/性能统计；`privileged` 命令分级 |
| 7.0.5 | 测试 | 无头命令解析测试；按键开关与历史持久化回归 |

#### 7.1 任务结果存档（约 1–2 周，随 Phase 3/4）

| # | 任务 | 说明 |
|---|------|------|
| 7.1.1 | 存档格式 recon | `/home/save/` 目录结构、`~index~`、`!desc.sii`、unit 字段（`save_meta_data`/`high_score_data`/`finished_missions`）与写回规则 |
| 7.1.2 | 存档服务 | 引擎无关 `SaveGame`（槽位/元数据/任务结果/高分/已完成任务/解锁）；文本 SII 读写（补齐 `SaveMetaData(Table)` 数据类） |
| 7.1.3 | 任务结果落盘 | 任务结束写入分数/评级/时间/乘客/违规记录；高分榜与 tier/rank 解锁联动 |
| 7.1.4 | UI 接驳 | MissionSelection 已完成标记、结算页写分、高分榜读取 |
| 7.1.5 | 验收 | 与原版存档字段语义对照；连续 3 任务 + 重启后状态保留 |

#### 7.2 设置与绑定持久化（3–5 天，随 Phase 4 Options UI）

| # | 任务 | 说明 |
|---|------|------|
| 7.2.1 | 配置 recon | `/home/config.cfg` 语法与 cvar 默认值；`/autoexec.cfg` 的用途与加载顺序 |
| 7.2.2 | ConfigService | 启动读取 → 应用 → 退出/修改时写回；缺省值、未知键保留、损坏回退 |
| 7.2.3 | 按键绑定 | game/user bindings 读写（`bind_cmd`/`bind_imp`/`unbind_*` 语义）；键盘/手柄 profile |
| 7.2.4 | Options UI 接驳 | 图形 profile（Modern/Classic）/显示/音频/操控/语言页与 cvar 双向绑定 |
| 7.2.5 | 验收 | 重启后配置与绑定保持；删除/损坏配置文件可回退默认；与原版 config.cfg 字段对齐 |

#### 7.3 原版地图编辑器（约 6–10 周，最大块）

| # | 任务 | 说明 |
|---|------|------|
| 7.3.1 | 编辑器 recon（P0） | 入口/启动方式、完整快捷键表、菜单命令、保存写侧字段顺序、`Services point` 私有类型；证据面：exe `.rdata` 内嵌配置、`base/ui/editor/*`、`.mbd` 尾块与口令 |
| 7.3.2 | MBD 读写保真（P0） | 扩展 `MbdFile`：读取并原样保留/写回**尾部 40 B 编辑器块**（`editorheader` + floats）；`SaveToFile` 后逐字节往返测试（bus1 全量 + 10 张地图）；未知/编辑器私有类型透传策略 |
| 7.3.3 | 编辑数据模型（core） | item/节点 CRUD、属性编辑（`Item/Node Properties`）、移动/吸附/复制粘贴（`~clpbrd.mbd`）、Undo/Redo（可后置）；引擎无关，可无头测试 |
| 7.3.4 | 编辑器 UI（Godot） | 自由相机/选择/框选/节点连接；移植 `editorhud.sii` + `editorhelp.sii` 布局与图标；文件对话框（打开/保存 `*.mbd`/导入） |
| 7.3.5 | 保存 / 导入 | 保存回 `base/map/*.mbd`（或用户目录）；导入外部/旧地图（`Import` 语义待取证）；Prefab 兼容检查（原版 `The new prefab is not compatible…`） |
| 7.3.6 | 验证 | ① 打开全部 10 张地图不崩；② 编辑后保存 → 正常加载；③ 原版游戏可再次打开保存结果（尾块/口令正确）；④ 无头往返与 UI 冒烟 |
| 7.3.7 | 与玩法联动 | 任务/路线数据（MBD `node_index`、BusStop、Mover）可在编辑器中查看；保存后 `--mbd-tests`/`MapDriveTest` 回归 |

**验收**：M6 全项（见 `parity-checklist.md`）；编辑器保存的地图可被移植版正常加载、可被原版再次打开编辑。

---

## 6. 总体时间线（参考）

以 10h/周估算，含 Agent 协作开销：

| Phase | 专注周数 | 大约日历 |
|-------|----------|----------|
| 0 基础设施 | 3–4 | 1 个月 |
| 1 世界管线 | 10–14 | 3–4 个月 |
| 2 车辆镜头 | 6–8 | 2 个月 |
| 3 游戏循环 | 12–16 | 4–5 个月 |
| 4 UI 音频 | 8–10 | 3 个月 |
| 5 scs/模组/平台 | 6–8 | 2 个月 |
| 6 增强/发布 | 4–6 | 1.5 个月 |
| 7 工具/持久化 | 10–14 | 2.5–3.5 个月 |
| **合计** | **59–80 周** | **约 14.5–20 个月** |

建议并行策略：Phase 1 后期可启动 Phase 2 车辆调校；Phase 3 垂直切片优先于 Phase 4 全 UI；Phase 7 的 7.0 控制台随 Phase 2 收尾、7.1/7.2 并入 Phase 3/4、7.3 编辑器在 M3 后启动。

> **实际进度（2026-10-20）**：Phase 0 完成；Phase 1 代码约 80%（正式验收 1/25）；Phase 2 **功能层大部分完成
> （Simulation-first 驾驶系统 + 无头验收 8/8 + 31/31，验收 11/26）**；Phase 3 未开始（0 行玩法代码）；Phase 7 于
> 2026-10-20 追加（未开始）。

---

## 7. 优先级总览

```
P0（阻塞一切）
  Phase 0 VFS
  Phase 1.1 PDD 移植 + 1.3 道路碰撞 + 1.2 全 Origin

P1（可驾驶可玩）
  Phase 2 车辆/镜头/输入
  Phase 7.0 调试控制台（开发基础设施，随 Phase 2 收尾）
  Phase 3 任务垂直切片（1 公交 + 1 监狱）

P2（完整游戏）
  Phase 3 全任务
  Phase 4 UI/音频
  Phase 7.1 任务结果存档（并入 Phase 3/4）
  Phase 7.2 设置/绑定持久化（并入 Phase 4）
  Phase 7.3 原版地图编辑器（M3 后启动，可先做只读浏览）

P3（发布形态）
  Phase 5 scs/模组/多平台
  Phase 6 PBR 增强与 GPL 发布
```

---

## 8. 风险登记

| 风险 | 影响 | 缓解 |
|------|------|------|
| PDD 移植复杂度超预期 | M1 延期 | 先支持直线路口，复杂路口迭代 |
| ~~AnimatedModel 格式不明~~ | Mover/动画缺失 | **已解除**（2026-10-16 已确认）：动画是独立 `.pma`（版本 3/帧数/骨骼数/时长/每帧时间），unit 属性 4 个；剩余工作是移植播放，不再是"格式未知" |
| scs 格式文档不足 | Phase 5 阻塞 | Phase 0–4 继续用 `base/`；参考 SCS Wiki |
| 单人 10h/周精力有限 | 整体延期 | 垂直切片；Agent 分模块并行；严格 Phase 验收 |
| 监狱线规则文档少 | M3/M4 评分争议 | 用原版录像/存档做黄金对照 |
| GPL 与第三方库 | 合规 | 整理 `THIRD_PARTY.md`（已有）；注意 Godot 引擎许可与 GPL 联动 |
| 路口接缝碰撞/高度未验证 | M2 驾驶可能颠簸/卡住 | 无头断言 prefab↔road 接缝 + `MapDriveTest` 脚本化穿越，Phase 1 收尾（1–3 天） |
| 文档与代码漂移（本轮核对 16 处） | 误导排期与后续会话 | 本轮已同步 `roadmap.md` / `parity-checklist.md`；`world-pipeline.md` 等其余文档待补 |
| 382 条 nullable warning 无门禁 | 真回归被警告淹没 | 对 `units` / `third_party` 加 NoWarn 或分批补 `?`；后续加 CI 门禁 |
| 行驶中 chunk 流 hitch 未测 | M2 驾驶体验 | `MapDriveTest` 默认已按范围流式加载（512/768 m，可用 `BUSDRIVER_MAP_STREAM_LOG=1` 观察）；仍需在行驶路径上补帧时采样 |
| 原版编辑器写侧行为未取证（入口/命令表/保存字段序/`Services point`） | Phase 7.3 可能延期或保存不兼容 | 先做 MBD 读写保真与只读浏览器，编辑功能按取证逐项开放；保存必须过"原版可再打开"门禁 |
| 存档/配置路径与格式未取证（`/home` 映射、`config.cfg` 语法、save 目录结构） | Phase 7.1/7.2 返工 | 先按字段语义实现自有格式并留迁移层，再对齐原版文件；用原版存档/配置做黄金样本 |
| 编辑器保存破坏原版兼容性（缺 40 B 尾块/口令、字段顺序） | 地图无法被原版打开 | `MbdFile` 保留尾块 + 10 张地图逐字节往返测试；保存后双端加载验证 |

---

## 9. 相关文档

| 文档 | 说明 |
|------|------|
| [parity-checklist.md](./parity-checklist.md) | 里程碑验收勾选清单 |
| [vfs.md](./vfs.md) | VFS 挂载与 `.scs` 支持 |
| [world-pipeline.md](./world-pipeline.md) | 地图分块加载与 Origin Handler |
| [building-generation.md](./building-generation.md) | Building 生成笔记 |
| [sign-generation.md](./sign-generation.md) | 道路附属 sign（显式记录 / 文本板 / 路侧模型行 / 随机街具 / fall 物理）生成机制 |
| [vehicle-physics.md](./vehicle-physics.md) | 车辆物理开发者指南 |
| [driving-simulation.md](./driving-simulation.md) | **Simulation-first 驾驶系统**：输入抽象/轮胎/变矩器/气压制动+ABS/ASR/缓速器/车辆功能/仪表/无头验收 |
| [../README.md](../README.md) | 项目安装与快速开始 |

---

## 10. 变更记录

| 日期 | 变更 |
|------|------|
| 2026-06-22 | 初版：基于项目现状与需求补充信息编写 |
| 2026-06-28 | §2 现状评估与 Phase 0–2 进度同步代码（VFS、分块加载、道路碰撞、Building、PBR、VehicleLoader） |
| 2026-10-15 | 证实 `base/bus_lane/prison_mission_ctrl` 类、`time_table_name`/乘客/评分字段 |
| 2026-10-15 | 评分事件号 → 玩法情形全量映射（含 `0x02` 晚点、`0x06` 到站 +100、`0x0C` 碰撞 −100、`0x11–0x14` 里程奖励、`0x16` 开门提示）；并**推翻**主文档 §3.20 两条结论 |
| 2026-10-16 | **按原版规则实现地形噪声**：`TerrainNoiseSampler`（256×256 无缝表 + 世界坐标取整查表 + 倍率 1.5/0.85/0）、`TerrainStripSampler`（新增世界坐标框架，仅第 3 行起生效）、`TerrainTransitionResolver`（16/8/4，删除 32）、`TerrainStripMeshBuilder`/`RoadMeshGenerator` 不再硬编码 `Percent0`；新增 `TerrainNoiseProbe`，全量 smoke 通过 |
| 2026-10-16 | 修复仓库隐患：`Bus Driver.csproj` 排除 `tools\**`，否则嵌套工程的源码与 `obj/bin` 被 Godot 工程通配导致 `dotnet build` 报 CS0579 / CS0101 |
| 2026-10-16 | **道路—道路过渡语义修正**：过渡终点列 `k = 本段列数 − (16\|8\|4)` 夹 ≥1，列 0 = 邻段剖面、列 ≥k = 本段剖面，混合改用 **smoothstep**（原为线性），且**过渡期同样加噪声**（原版无条件施加）；`GetStartBlendFactor` → `GetEndBlendFactor`。全量 smoke 与 693 组边界验收通过 |
| 2026-10-16 | 12/12 Origin 类型名、`AnimatedModel` = 独立 `.pma` 动画 + 4 个 unit 属性、`Mover` 速度/延迟来自 MBD 记录、`CutPlane` 实为区域 cutter（非渲染裁剪）。§1.2/§2.2 三行状态同步更新 |
| 2026-10-16 | **MBD Origin 类型码确定性确认**：12 个数值码全部与仓库枚举一致，但原版还有**第 13 类 `0x05 = mission_point_item`**（记录体 65 B）。已补 `MbdFile.MissionPoint` + 枚举 + `case`，并把 `default` 从「报错后 continue」改为**抛异常致命失败**（否则遇到未知码会整表错位）。另核实 Model 记录实为 **81 B**，此前的「118 B / 61 B」均为误记，**无需补丁** |
| 2026-10-16 | MissionPoint 收口：新增 `MissionPointOriginHandler`（写入 `WorldRegistry.MissionPoints`，为 Phase 3 任务点铺路）+ `--mbd-tests` 回归测试（记录体必须恰好 65 B 且读写对称；未知类型码必须抛 `InvalidDataException` 而非跳过导致整表错位） |
| 2026-10-16 | **`.pma` 动画体语法解出**（47/47 逐字节，5 条头部关系主 agent 独立验算全中）：`+0x1C` 是**字节**偏移 `=0x2C+4×帧数`、`+0x20=+0x1C+骨骼数`、`+0x24=` 文件长度 `=+0x20+帧数×骨骼数×56`、`+0x28=+0x24+12×帧数`（虚拟、EOF 之外）。体 = 每通道 1 字节的 **PMG 骨骼索引** + frame-major **56 B** 记录（`+0x10` 局部旋转四元数/含 bind、`+0x20` 位移、`+0x2C` 缩放，分量序 w,x,y,z）。判据：`\| \|q\|−1 \|` ≤ 1.8e-7、帧 0 == PMG bind（7 对）、逐帧最大 31.4°、世界动画闭合 7/7。新增 `PmaSample`/`PmgBoneTable`，重写 `PmaFile`/`PmaAnimationPlayer`（`HasTransformTrack=true`） |
| 2026-10-16 | **动画在引擎内跑通并修掉两个致命缺陷**：新增 `scenes/dev/MoverAnimTest.tscn`（并排加载 6 个带动画的 mover，HUD/控制台每秒打印每根骨骼的 `rot(1s)`/`pos(1s)`）。headless 实测抓出：① 轨道路径扁平 `PmaRig/Bone{i}` 与**嵌套** rig 不匹配 → 子骨骼轨道全部解析失败；② `PmaFile.TimeAtFrame` 返回每帧**增量**而非累计时间 → 所有关键帧挤在同一时刻、姿态恒定。修复后实测 heli `rot≈1.31`、旗子 `rot≈0.43/pos≈8.1m`、招牌 `0.10/0.05`、吊车1 `pos≈4.2m`（位移型） |
| 2026-10-16 | **修正动画错位：改用 PMG 自带 bind 表（权威）**。作者目视发现 `crane1a` 错位、`crane2a` 与原版不符、`heli` 旋转不对，根因是上一轮的"几何最近骨骼"启发式指派错误（`crane1a` 本体 458 顶点错位、`crane2a` 165/330、`heli` 主旋翼盘被拆成 12/12），改用权威 bind 表：`bindOffset`=组号、`unint0`=slot stride、`bindBones`=索引、`bindWeights`=u8/255 且每组和精确 255（101/102 组，唯一例外 `waterpump` 未蒙皮组）；坐标帧改用 `transform`/`transformReversed`（补上此前遗漏的骨骼 **scale**，`restaurant2` 偏差 9.13→9.5e-7、`waterpump` 1.55→1.9e-6）。判据：frame-0 装配几何 == 源模型（全 8 对最坏 3.8e-6）。**遗留**：138 个混合权重顶点仍按主骨骼刚性处理（`flags` 最坏 0.879），彻底修好需 `Skeleton3D`+`Skin` |
| 2026-10-16 | **修正"面不完整"：跨 bind 组的三角形不再被截断**。作者目视发现旗子的面残缺。根因：`PmgSkinBinding.BuildGroupTriangles` 对跨组三角形只加入"属于本组的那部分顶点"，导致面丢失**且索引列表失去 3 的倍数对齐**，该组之后所有三角形顶点配对全错。量化：`flags.pmg` mesh0 共 222 个三角形，**186 个跨 3 根骨骼、6 个跨 2 根**（86%），旧实现下 12 个组的索引数不是 3 的倍数。修复：跨组三角形完整发射，外来顶点以"额外成员"加入该组并由调用方变换到该骨骼空间。判据新增：每个源三角形必须至少被一个组画出、每组索引数必须为 3 的倍数。探针实测 **3547 → 3732 个三角形（接缝重复 185），0 缺失** |
| 2026-10-16 | **改用真加权蒙皮（CPU LBS），消除"多层分离"**。作者目视发现旗子动画时散成多层——根因是上一条为修"面残缺"引入的**接缝重复绘制**（同一跨组三角形被每根骨骼各画一份，`duplicates=185`），骨骼一旋转这些副本就分开。改为每源 mesh **一个** `MeshInstance3D` + 逐顶点（≤4，stride=5 时取最大 4 并归一化）LBS：`v' = Σ wᵢ·(Mᵢ(pose)·invBindᵢ)·v`，骨骼矩阵由 `.pma` 采样 + `PmgBoneTable.Parents` 合成（引擎无关，`PmgSkinnedMesh`），实例侧每帧从 `PmaRig/Bone{i}` 合成 pose 并更新网格。**数字**：flags 实例 13 → **1**、三角形 3732 → **3547（重复 0）**、加权蒙皮误差 0.997 → **3.815e-6** 模型单位、ship vs 双精度参考 8.219e-1 → **4.486e-6**；引擎内 frame-0 校验 flags 2.3e-6 / heli 4.8e-7 / crane1a 1.4e-6。**同时纠正一条我下错的判据**：曾要求"边长比 ≤2%"，实测真 LBS 自身就有 flags 75.86%、heli 822.65%（共位顶点被 100% 绑到不同骨骼，是数据自带），该指标已降级为**仅诊断输出**，门禁改为"ship ≤ 加权参考 1e-5 + 每三角形只画一次 + 单实例" |
| 2026-10-16 | **修复"所有模型不可见"（渲染级，headless 抓不到）**。真蒙皮上线后作者报告测试场景里模型全都不显示；headless 显示一切正常（三角形/顶点/骨骼姿态都对、0 ERROR），因为 headless 不渲染。用新加的截图通道（`BUSDRIVER_CAPTURE=<png>` + `BUSDRIVER_CAPTURE_FOCUS=<slot>`，非 headless 跑）拿到真实画面确认"确实什么都没画"，再逐层定位：**`Mesh.GetAabb()` 恒为 0** → 渲染器剔除整个实例。根因是 `PmgSkinnedMeshInstance` 把普通 `Vector3[]`/`int[]` 直接赋给 `Godot.Collections.Array`，得到的是**非 packed 的 Array**，Godot 照单全收、表面也建得出来，但 AABB 算成 0。修复：用 `Variant.From(...)` 传 packed 数组（`PackedVector3Array`/`PackedInt32Array`），并在每次重建表面时重新发布（`Variant.From` 会复制数据）。修复后 `meshAabb=33.2`、`instAabb=33.2`，截图确认吊车/招牌/旗杆/直升机全部可见。**教训：Godot 侧功能必须真渲染验证一次**（`Skeleton3D` 路线当时也踩过同类"接受的格式"坑）|
| 2026-10-17 | **Mover 与调试标记解耦 + 修掉重复挂载**。作者问"自由视角场景是否加载 Mover"：origin 一直会分发到 Mover handler，但 `WorldLoadTest` 的 `ShowDebugMarkers = true` 让 handler 短路成只造一个空 `Path3D`（Path3D 不渲染几何）→ 看不到 mover。新增独立开关 `WorldChunkManager.SpawnMovers`（默认 true）与 `ShowMoverPaths`（默认 false，附加 MBD 路径便于观察），`ShouldSpawn` 对 Mover 用 `SpawnMovers \|\| ShowMoverPaths \|\| ShowDebugMarkers`；`WorldLoadTest` 显式打开 `SpawnMovers`；`MbdSceneBuilder` 同步透传。顺带修掉一个真 bug：Mover handler 自己 `ctx.Parent.AddChild` 过一次、`WorldChunkManager` 又挂一次 → Godot 报 `Can't add child … already has a parent`（`MapDriveTest` 每次加载约 26 条 ERROR）；现在 handler 只返回节点、由管理器挂载，与其它 handler 一致。实测：`WorldLoadTest` 1 个 mover（流式范围内、带 `restaurant2.pma` 动画）、`MapDriveTest` 26 个（13 个带动画），两者该错误均为 **0**；截图确认自由视角下招牌 mover 正常显示 |
| 2026-10-17 | **修正 Mover 运动语义（4 处）**。作者对照原版报告两个现象，追出四处问题：① **`speed=0` 被当成 1 单位/秒**（`MoverPath` 里 `speed > 0 ? speed : 1f`）→ "静止"的飞机缓慢漂移；改为真静止（`IsParked`，10 秒位移实测 0.000）。② **存储的节点顺序与行进方向相反**：原版把 mover 放在**最后一个**节点（作者实测 2181 停在 5005），且由此行进朝第一个节点；新增 `MoverPath.FromMoverRecord` 统一反转（并同序反转 control 长度）。③ **`FollowDir` 朝向差了 180°**：PMD 模型是 **-Z 朝前**（几何判定 `plane_big.pmg` 尾翼在 z+：maxY 11.38 vs 3.50；项目里车辆正是用 `VehicleCoordinateFix.ModelYawCorrection = π` 补偿）→ yaw 改为把 **-Z** 对准行进方向。④ **切线长度被当导数**（乘整段弦向量）→ 航线长度算出 **1 312 740** 单位（实际 2 756）。另修**区块归属**：mover 的 `dataHead` 包围盒覆盖整条航线，`GetOriginCenter` 取包围盒中点会把 2 km 航线登记在中途 → 起点附近永不加载；改为按**起飞节点**登记。探针新增护栏：起点必须等于最后节点、路径长度不得超折线 4 倍、`speed=0` 不得漂移。实测：`WorldLoadTest` 相机在起飞点可见 2190 逐秒位移 `(3082,30,2434)→(3056,32,2447)`、yaw 117.6°（期望 116.5°）；静态 2181 `pos=(2611,28,2482)` 恒定、`yaw=144.5` 恒定；截图确认机头朝前 |
| 2026-10-17 | **修正上一行的方向语义（重要更正）**：上一条把"节点顺序与行进方向相反"当成规则，导致**静止飞机朝向反了**（作者目视发现）。正确语义是：**行进沿存储顺序（首→尾）**，`FollowDir` 的 -Z 机头指向该方向；**`speed=0` 的 mover 是静态道具，被摆放在最后一个节点**（这是"摆放"规则，与行进顺序无关）；单向 mover 到末端**环绕**重来，`BounceAtEnd` 的才在两端**掉头往返**。实测：2181 `initial=(2610.91,28.10,2481.83)`=节点 5005、`yaw=-35.5°`（沿 5004→5005，与上一版相反）；2190 首节点=(946,225,1366)、1 leg 47.4 s、`flips=0`、下降（着陆循环）；4700 `flips=2`=**往返** ✓。另新增观察模式：`BUSDRIVER_MOVER_ORIGIN=<origin>`（直接构建某条地图 mover，不走区块流式加载，因此永不卸载；`dir`/`legs`/`along` 见 HUD）+ `BUSDRIVER_MOVER_TIMESCALE=<n>`（长航线快速看到掉头）；`--mover-info all` 列出全部 26 个 mover（本轮统计：**7 个往返、14 个静止**）|
| 2026-10-17 | **修正静止 Mover 的停放点**。作者发现两架停放飞机的机身有一部分越出机场围墙（原版完全在墙内）。上一版把静止 mover 摆在**最后一个节点**，这与移动 mover 的"首节点起步"不一致，且恰好把飞机沿机身方向外移约 **30 m（半个机身）**。用**俯视对比**判定三个候选（首节点 / 中点=记录 `dataHead` 盒心 / 末节点）：末节点时机头正压在围墙线上、右侧那架越线；**首节点**两架整体退回墙内且有余量。据此把默认改为**首节点**（与移动 mover 统一），并保留运行时开关 `BUSDRIVER_PARK_AT=first|mid|last` 供与原版对照（作者确认首节点行为正确后，该调试开关已连同 `MoverPath.ParkPlacement` 一并移除）。区块归属同步改为按首节点。实测 2181 `initial=(2593.71,28.10,2505.92)`（节点 5004，原为 5005）、`parked=True`、`yaw=-35.5°`；探针改为断言"起点=首节点"；全部探针 PASS、smoke OK、MapDriveTest 26 mover/0 错误 |
| 2026-10-17 | **修正长航线 Mover 的加载机制（多区块归属 + 引用计数）**。作者验证 4700（航线节点 10912→10915，约 5.3 km）时发现：只在 10912 附近能看到它，到 10915 附近整条 mover 已被卸载。原因是每个 origin 只登记到**单个**区块（mover 用首节点）。改为：mover 按**航线实际经过的每个区块**登记（沿 `MoverPath` 以 1/4 区块=64 m 步长采样，覆盖曲线而非仅弦线），`WorldChunkManager` 对这类"多区块 origin"做**引用计数**——挂到 map root（不属于任何区块）、任一宿主区块加载时首次生成、最后一个宿主区块卸载时才释放，因此**不会重复生成**。实测：索引 485 区块（原 462）、**15 个多区块 origin**；相机放在 10915 附近时 `mover_4700_4` **已加载并逐秒移动**（修复前完全不生成），放在 10912 附近同样只生成 1 次；`MapDriveTest` 仍是 26 个 mover、无重复；全部探针 PASS、smoke OK |
| 2026-10-17 | **修复 `model.def` 的 `use` 列被误当成生成开关**。作者对照原版发现 origin 2438（`(911.52,5.60,-399.18)`）处应有停车场模型，而移植版该处是空地。根因：`ModelDefLoader.GetModel` 把 `model.def` 首列 `use=false` 当作"不生成"，但地图本身放着 **20 个**引用 `use=false` 条目的 Model origin（2438 → model 26 `/model/plaza/corner2_parking.pmd`，另有 model 1 / 25 / 26 等）→ 这些对象被静默跳过。改为：**显式放置的 origin 只要有 PMD 路径就生成**，`use` 列仅作信息保留（`FindByPmd` 同步不再过滤 `Enabled`；空路径/越界仍返回 null）。实测：相机对准 2438 前后截图对比，修复前该处为纯空地，修复后出现整片停车场标线；同一视角 `Origins spawned 179 → 180`（仅多出这一个 origin）。新增 `--origin-info <index>|all-models` 探针；全部探针 PASS、smoke OK |
| 2026-10-18 | **道路附属 sign 生成**：搞清原版两类来源并移植——MBD Road 记录里的显式 sign 数组（96 B/条：`signNum`/`offset`/`flag`/`posCoef`/`height`/`rotation` + 3 块板的 road/city/dir token）与 `RoadData.modelNum/modelOffset/modelDistance` 的路侧自动重复行（单位 cm，按段中点向两端等距布置）。放置 = 节点方向构造的三次 Bezier 曲线（`posCoef` 为参数）+ 横向 `offset` + 竖直 `height`，朝向按 `offset` 侧别对准各侧来车；文本板 overlay 按 PMG locator 名称块（`sign.city1_N`/`sign.arrow_N` 等）挂 `city/road/dir/arrow.pmd` 的 look，箭头编码来自 `flag` 位。新增 `src/core/world/{SignPlacement,SignOverlay,RoadSideSigns}.cs`、`src/world/SignSpawner.cs`、`SignDefLoader`、`WorldChunkManager.SpawnSigns` 开关与 `--sign-probe`/`--sign-tests`（含在默认 smoke），并写 `docs/sign-generation.md`。实测 bus1：890 显式 sign / 237 条道路 + 2332 路侧自动实例（路灯/桥墩）；截图验证 origin 18 门架（3 块中文城市板 + 直行箭头）与 origin 26（2 板中型牌、4 个可撞倒桶、中央灯杆）；MapDriveTest 无 sign 相关 ERROR。遗留：倒地物理、`short` 距离剔除、`random_signs` 池、限速牌自动生成、灯贴花 offset 精确语义（见 `sign-generation.md` §9） |
| 2026-10-18 | **sign 剩余行为收尾**：① `fall=true` 条目改为 `RigidBody3D`（碰撞来自 `.pmc`，缺失时用模型 AABB 兜底；质量按碰撞体积估算、低重心、可休眠），车辆可把桶/锥/灯撞倒；新增 `scenes/dev/SignPhysicsTest.tscn` 无头回归（静置 0 漂移、灯杆倾角 0.2°、重盒撞桶位移 6.6 m，PASS）。② 实现第三类来源 `random_signs` 随机街具：条件（CityRoad、无 NoRandomSign、铺装人行道等）+ 每路 3–5 个池内随机家具 + 按道路 origin 确定性 LCG；bus1 实测 16 条路/66 个实例，截图确认长椅/电话亭落在人行道。③ `--sign-probe furniture` 探针、`SignTests` 增加随机街具回归（含在默认 smoke）。④ MapDriveTest 全图加载（含全部 sign 刚体）7.0 s、无 sign 相关 ERROR。剩余近似：物理质量/重心参数、随机街具 PRNG 样本与原版不同、灯贴花投影盒系数（见 `sign-generation.md` §9） |
| 2026-10-19 | **修复 sign 刚体出生时自己倾倒/掉下高架**：作者报告路灯等 `fall` 物体生成后会因与路面挤压或高架边缘无支撑而倒下。实现「出生即睡眠」：`fall` 刚体进入场景树即 `Sleeping=true`，不计算重力/接触，保持数据里的作者姿态，直到被车辆/运动物体碰撞才唤醒；Godot/Jolt 会在刚体插入物理空间的头 1–2 帧重置睡眠，故新增短命 `SignSleepGuard`（前 8 个物理帧重申睡眠后自删）。`BUSDRIVER_SIGN_SLEEP=0` 可关闭做 A/B。新增 `scenes/dev/SignIdleAudit.tscn` 全图 idle 审计：**2898 个 fall 刚体全部睡眠、150 帧零漂移**；`BUSDRIVER_SIGN_AUDIT_FULL=1` 连同 prefab/model/building/mover 全量生成时同样 PASS（6448 origins）；关闭 spawn sleep 时同一审计失败（A/B 对照）。`SignPhysicsTest` 复跑确认睡眠体被重盒撞醒并翻倒（桶位移 24 m）。MapDriveTest 7.8 s、无 sign 相关 ERROR；截图确认 origin 26 桶/灯/牌与随机街具仍正常。 |
| 2026-10-20 | **里程碑/现状同步**：新增 §1.2 当前状态列与 §2 状态快照、§2.5「最近工作与验证入口」。核对 119 项 parity：M0 0/7、M1 1/25（仅 M1-16）、M2 0/26、M3 0/21、M4 0/24、M5 0/16。修正本文档与代码的漂移：Origin handler 12→**13**（含 MissionPoint）、AnimatedModel「静态回退」→**真 LBS 蒙皮 + `.pma` 轨道已实现并目视验证**、Mover「Path3D 占位」→**运动/动画/多区块归属已实现**、Modern 材质 `world_pbr.gdshader`→`shaders/materials/*`（16 族）、PDD 网格为**默认关闭的简化实现**、`THIRD_PARTY.md` 已存在 |
| 2026-10-20 | **缺口量化**：路口接缝碰撞/高度无断言（M2 前需补）；`Mission.sun_idx/sky_idx` 无消费者；Classic 仅环境变量切换；植被已勾选但原版逐点对照未做；行驶中 chunk 流 hitch 未测；全图静止基线白天 92.3 fps / 夜间 66.0 fps（出生点） |
| 2026-10-20 | **路口 4174 发黑修复**：`e944e82 fix(loaders): whiten the unpainted vertex colour on road-marking decals` 把路面标线 decal 的未绘制顶点色改白（此前 `prefab_4174_3` 的 `line_white_cross` 面 16 个顶点色全黑，`pbr_decal_over` 乘 `2×COLOR` 后整块发黑）；同批 `5e7ce24 feat(materials): mask specular and environment reflection by the base texture alpha`、`fcfd5a2 feat(dev): dump meshes near a point to debug dark decals`（`BUSDRIVER_DEBUG_MESH_AT` 探针转正） |
| 2026-10-20 | **开发计划追加 4 项原版能力（用户需求）**：地图编辑器（加载/编辑/保存/导入）、反引号调试控制台、任务结果存档、设置等持久化；新增里程碑 **M6** 与 **Phase 7**（约 10–14 周，总工期 59–80 周）。已取证支撑：游戏数据自带 `base/ui/editor/*`（editorhud/editorhelp + 图标/指针/bcgmap/startpos 材质）、`base/system/console/console.sii`；exe `.rdata` 内嵌默认绑定（`grave` → `ui t console:system_02` privileged；编辑器 `e/m/d/p/n/c/f/esc/space/s/f1/h/num±/r/i/b/keys/a/f7/g → edit_1..edit_30`）、菜单命令（New/Move/Delete/Item/Node Properties/Import）、`Map Binary Data Files (*.mbd)` 对话框、剪贴板 `/home/~clpbrd.mbd`；持久化路径 `/home/config.cfg`、`/home/.history.sii`、`/home/save/`（`~index~`、`save_meta_data*`、`high_score_data*`、`finished_missions`）；MBD 尾部 40 B 编辑器标记（3×f32 + `editorheader` + 4×f32，10/10 地图）。详见 §2.6 与 Phase 7 |
| 2026-10-20 | **Simulation-first 驾驶系统（用户需求：原版手感糟糕，做成更真实/更有模拟性的驾驶系统）**。新增 `src/vehicle/input/`（`IVehicleInputSource` 键盘+手柄/脚本/方向盘预留、`VehicleCommandState`）、`src/vehicle/systems/`（车门联锁+PMA、雨刮、灯光）、`src/vehicle/ui/`（`VehicleDashboardHud`）；物理层升级：`TireModelPreset` 载荷敏感 μ/松弛长度/滚动阻力、`TorqueConverterComponent` 液力变矩器+油门相关自动换挡、`BrakeSystemPreset` bar 级气压制动+载荷感知分配+驻车弹簧、`VehicleDrivingSystems` 逐轮 ABS/ASR/多挡缓速器、非线性速度敏感转向+FFB 自回正、SII 单位标定（`VehiclePresetBuilder`）。**修复 4 个真实 bug**：阻尼叠加锁极速（~30 km/h）、转向符号反转、防倾杆符号相反、代码巴士悬架几何不自洽。新增无头回归 `VehicleDynamicsTest`（T1–T8，8/8 PASS）与 `VehicleSystemsTest`（31/31 PASS）、`VehicleTelemetry`；文档新增 [driving-simulation.md](driving-simulation.md)，同步 `vehicle-physics.md`/`parity-checklist.md`（M2 勾选 11 项）。**验收目标调整**：M2-10/M2-44 两项原版对等目标按用户要求不再追求。 |
| 2026-10-20 | **MapDriveTest 地图加载改为按范围流式加载（用户需求）**。`MapDriveTestScene` 不再 `SpawnAllChunksOnReady=true`：默认只加载跟车相机 512 m 内区块、768 m 外卸载（实测出生点 **9/485 chunks、75/7615 origins**，全图模式仍保留 `BUSDRIVER_MAP_LOAD_ALL=1`/`LoadWholeMap`，`BUSDRIVER_BENCH=1` 自动全图）；出生点区块预加载完成后才生成车辆，并用 `road\|terrain` 掩码向下射线把车辆落到真实路面（`MapDriveTest: spawn ground at Y=-5.40`）。新增 `WorldChunkManager` 小 API：`StreamingEnabled`、`IsPositionLoaded`、`HasChunkAt`、`TotalChunkCount`、`SetStreamingCamera`；新增无头自检 `BUSDRIVER_MAP_STREAM_TEST=1`（初始范围 → 传送到地图内 1.28 km 外 → 断言旧区块卸载/新区块加载/数量不累计）实测 **MapStreamTest PASS**（spawn 9 chunks → far 12 chunks，spawn chunk unloaded=True，exit 0）；`BUSDRIVER_MAP_STREAM_LOG=1` 打印每秒统计。截图确认流式模式下画面/仪表正常。 |
