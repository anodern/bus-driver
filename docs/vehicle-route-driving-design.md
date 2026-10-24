# 车辆与线路驾驶设计方案

> 更新日期：2026-10-21。输入抽象、车门联锁/PMA、车辆功能与仪表已完成；引擎无关的任务/线路数据层（`src/core/game/`）已实现并通过无头验证；本文的任务状态机与 `RouteDriveTest` 仍为待实施设计。当前优先级见 [roadmap.md §2.7](roadmap.md#27-下一步执行顺序2026-10-21)。

## 1. 目标

下一阶段聚焦“一条公交线路完整可驾驶”的垂直切片，暂不继续扩展底层车辆物理、AI 交通或完整菜单。

新增 `RouteDriveTest.tscn`，实现：

1. 从任务 SII 加载线路、地图和指定车辆。
2. 在任务起点生成车辆。
3. HUD 显示下一站、距离、计划时间和乘客数。
4. 正确识别目标站、错误站和冲站。
5. 停稳、拉驻车制动、开门后完成上下客。
6. 关门发车后自动切换下一站。
7. 跑完全线后显示时间与基础评分。

首个版本只实现 `bus_lane_mission_ctrl`。监狱线、AI 交通、3D 乘客、完整导航和原版评分对等放到后续阶段。

## 2. 现有基础与缺口

### 2.1 可直接复用

- `VehicleController` 已有完整物理输入和车辆状态。
- `VehicleLoader` 可从车辆 SII 生成模型、轮组、碰撞和物理参数。
- `BusStopZone` 与 `BusStopOriginHandler` 已生成站点触发区。
- `MapDriveTestScene` 已验证整张地图可以驾驶。
- `MapDriveTestScene` 默认按范围流加载（512/768 m），先等出生区块与碰撞就绪，再生成车辆并射线落地；线路场景复用此顺序。
- `IVehicleInputSource`、`VehicleCommandState`、独立 `door_toggle`、`VehicleDoorSystem`、PMA 绑定与 `VehicleDashboardHud` 已实现。
- 2026-10-21 复跑动力学 8/8、车辆功能 40/40（S6 时 53/53）、核心烟雾测试与 MapStreamTest 通过；A/D 转向方向、车门 PMA 动画、调试无联锁已修；`bus1.mbd` 包含 279 个站点、3 个 QuestPoint 和 7615 个 Origin。MapStreamTest 退出有资源占用诊断，仍需排查。

### 2.2 主要缺口

- `src/core/game/` 数据层已实现：任务目录扫描、`airport1` 线路装配、数组/资源/引用校验、`--dump-missions` / `--dump-route airport1` 与 `MissionDataTests`（135 项）。运行时核心也已实现：`RouteSession`（状态机、分段倒计时、乘客上下车、错误站拒绝）、`ScoreLedger`（原版事件子集、质量分、准点分、里程奖励）、`RouteDebriefing`（结算行）。
- Godot 适配层已实现首版：`RouteDriveTestScene`（按 `RouteDefinition` 加载地图/车辆/spawn/环境/站点/流加载）、`RouteDriveController`（逐帧推进、按进站段方向的停靠判定、开门确认/停站计时、错误站提示、结算）、`RouteHud`（线路/下一站/停车准确性/时刻表/乘客/车门/评分/结算面板），场景 `scenes/dev/RouteDriveTest.tscn`。
- 仍未实现：选关/线路列表菜单 UI（`MissionCatalog.MenuEntries` 已就绪）、正式结算/任务选择 UI、音频、AI 交通、监狱线数据管线与玩法；`DoorServicePoint` 与驻车制动联锁停靠、冲站记录、评级阈值映射、交互式（非自检）实车驾驶验收；任务状态跨区块卸载保留只由引擎无关 `RouteSession` 结构保证，尚未做卸载/重载回归。
- 监狱线 `prison_mission_ctrl` 数据管线未实现，`RouteAssembler` 对此显式报“控制器类型未实现”。
- `WorldRegistry` 依赖区块实际生成后才收集 QuestPoint，不能作为线路权威数据源（数据层已验证不需要它）。

## 3. 分层架构

### 3.1 引擎无关数据与规则层

代码放入 `src/core/game/`，命名空间使用 `BusDriver.Core.Game`。

```text
MissionCatalogEntry（任务目录行）
└── RouteDefinition（RouteAssembler 产物）
    ├── RouteSpawnPose（首站节点 position + 首段行车方向，含来源说明）
    ├── VehicleSiiPath / VehicleModelPath / VehicleCollisionPath
    ├── Suns / Skies（sun_idx / sky_idx 经 SunSkyDatabase 解析）
    └── RouteStopDefinition[]
        ├── StopId / StopNum / MbdNodeIndex
        ├── Vec3 Position / Direction（Forward）
        ├── PlannedDriveSeconds / PlannedDwellSeconds
        ├── PlannedArrivalSeconds / PlannedDepartureSeconds
        ├── EnteringPassengers / MaxLeavingPassengers
        └── CameraPlacement / PassengerModelPath
```

核心类型（`src/core/game/`，均已实现）：

| 类型 | 职责 |
|---|---|
| `MissionCatalogLoader` | 通过 `GamePaths.Vfs` 枚举 `def/route/*.sii`，生成任务目录与解析错误 |
| `RouteAssembler` | 关联 Mission → `bus_line_data_table.data_table[i]` → `bus_line_data.node_index` → MBD `BusStop.stopID` → `BusStop.nodeIndex` → MBD 节点；不依赖 QuestPoint 或区块生成 |
| `RouteDefinition` / `RouteStopDefinition` | 引擎无关线路/站点数据，含时刻表累计、乘客数组、相机 placement 与资源路径 |
| `MissionDataException` | 携带任务 ID、字段名和具体原因，命令层据此返回非零退出码 |
| `RouteSession` | 线路运行状态机（已实现）：`Idle→EnRoute→AtStop→Finished`、分段倒计时、时刻表早晚点、先下后上/容量上限、错误站拒绝、事件流 |
| `TimetableEvaluator` | 数据层已算入 `RouteDefinition` 的 `PlannedArrival/DepartureSeconds`；运行时倒计时与 `ScheduleDelta` 已并入 `RouteSession` |
| `PassengerLedger` | 上下客、载客量和容量已并入 `RouteSession`（首版只记数量，不生成角色） |
| `ScoreLedger` / `RouteDebriefing` | 原版事件子集（分值/质量比例）、两项 0..1 质量分与显示分、准点分、里程奖励、罚分累计（已实现）；`RouteDebriefing` 生成 6 行结算文本 |
| `DrivingEventLedger` | 冲站/开门行车等事件仍待实现；当前仅有错误站、晚点、到站、完成事件 |

核心逻辑不得持有 `Node3D`、`Area3D` 或 Godot `Vector3`，世界坐标统一使用引擎无关的 `BusDriver.Core.Vec3`。`FsVec` 是 `src/FsVec.cs` 中 Godot 侧的 `Vec3→Vector3` 转换器，`src/core/` 禁止引用，故本层用 `Vec3`，Godot 适配层再经 `FsVec` 转换。

### 3.2 Godot 运行时适配层

代码放入 `src/game/`，命名空间使用 `BusDriver.Game`。

| 类型 | 职责 |
|---|---|
| `RouteDriveController` | 任务加载、地图初始化、车辆生成、线路推进（已实现；停靠检测/服务流程首版内联，未拆独立 adapter） |
| `RouteDriveTestScene` | 开发场景：`RouteDefinition` 解析、环境/流加载/车辆生成/站点呈现与 `BUSDRIVER_ROUTE_SELFTEST` 无头自检（已实现） |
| `RouteHud` | 显示阶段、下一站、距离、计划/实际、乘客、车门和评分/结算面板（已实现；首版代码构建 UI） |
| `StopDetectorAdapter` / `StopServiceController` | 首版由 `RouteDriveController` 内联实现（半径+进站段方向+静止保持判定、`DockingReady` 后由玩家开门确认、停站计时）；服务点与联锁拆分待 P3 |
| `RouteStopPresentation` | 已实现（2026-10-22）：地图区块流生成站点 plate/shelter/zone，`BusStopSpawner.SetPlateActive/IsPlateActive` 切换 active/inactive 站牌，`RouteDriveTestScene` 按 `RouteSession.NextStopIndex` 高亮目标站的橙色停车区域（见 §5.3）；2026-10-24 起按 PMD look 名 `active/inactive` 切换站亭的绿色/灰色表情，并在世界加载/区块生成阶段一次性应用（见 §5.4） |

线路状态机：

```text
Loading → Briefing → EnRoute → Approaching
        → Docked → Boarding → ReadyToDepart
        → EnRoute → … → Completed / Failed
```

## 4. 线路数据组装

### 4.1 数据源

- Mission SII：地图、车辆、线路名、行驶时间、停站时间和乘客数据。
- `BusLineData` / `BusLineDataTable`：线路节点和顺序。
- MBD `BusStop`：`stopID`、`stopNum` 和世界节点。
- MBD `QuestPoint`：任务名与任务节点（本次 `airport1` 验证表明线路组装不需要它；保留供后续任务标记/任务点使用）。
- `bus_stop.def`：站点模型、站牌和检查半径。

### 4.2 组装规则（已实现并验证，2026-10-21）

无头验证入口：

```powershell
dotnet run --project tools/BusDriver.Smoke -- --dump-missions
dotnet run --project tools/BusDriver.Smoke -- --dump-route airport1
dotnet run --project tools/BusDriver.Smoke -- --mission-tests
```

`airport1` 实测关联链（5/5）：

```text
/def/route/airport1.sii：mission.airport1（controller_type=bus_lane_mission_ctrl，
  vehicle_data=vehicle.xmq61271, time_table_name=/def/mission/airport1.sii, map_name=bus1）
→ data_table[0..4] = _nameless.1072.FFB8 / _nameless.106C.57C8 / _nameless.106C.57E0 /
  _nameless.106C.57B0 / _nameless.107C.CFF0
→ bus_line_data.node_index = 490 / 199 / 189 / 202 / 406
→ MBD BusStop.stopID = 上述值（origin 6826/5432/5073/5583/5716）
→ BusStop.nodeIndex = 15340 / 12548 / 11823 / 12896 / 13169
→ MbdNode.position / direction
```

- `bus_line_data.node_index` 的业务语义是 **`BusStop.stopID`**，不是 MBD 节点索引；误按节点索引或 origin 索引解释在 `airport1` 上 5/5 失败。
- 站序完全由 `data_table` 指针顺序决定；`airport1` 由数据得到 **5 站**（不是硬编码，也不是按距离凑数）。
- 起点/朝向：route 与 mission SII 均无 spawn/start/position 字段；出生**位置**取首站解析出的 MBD 节点 `position`，出生**朝向**取首段（站 0→站 1）行车方向。依据：`airport1` 首站 `node.direction` 归一化朝向为 −102°，与首段方向 167.001° 相差 90.999°；对全部 35 条可解析公交线统计，首站 `node.direction` 与首段方向夹角中位数 92.4°（35 条中 34 条 > 45°），说明站点 `direction` 指向站台/路侧而非行车方向，直接用作车辆朝向会让车横在车道上。`bus_stop_cameras[0]` 是距首站节点 18.012 m 的站台电影机位，不是车辆位姿；不按“下一站方向”或“最近站点”推断（首段方向来自时刻表站序，不是最近点）。
- 数组校验（全部显式报错，不做补齐/回退）：`driving_times` / `bus_stop_times` / `entering_passengers` / `max_leaving_passengers` / `bus_stop_cameras` 的声明计数与条目数、条目数与站数必须一致；`passengers` 允许条目数≠站数（缺项记为空，非空模型路径必须经 VFS 存在）；`icons` 是任务级数组（`airport1` 4 条），不参与站数校验。
- 资源校验：地图 `/map/<map_name>.mbd`、时刻表、任务车辆（枚举 `vehicle/**/*.sii` 后按 unit 名忽略大小写唯一匹配）、车辆 `model` / `collision`、`sun_idx` / `sky_idx` 均必须存在；缺失时抛出 `MissionDataException(任务, 字段, 原因)`，CLI 以 exit 1 结束。
- 运行时首版已实现（2026-10-21，`RouteDriveTest` 自检 PASS，见 §8/§11.2）；剩余为停靠服务点/驻车联锁、冲站记录、评级阈值映射与真实驾驶验收（见 §10）。

正式线路必须使用原始任务中的 ID、Token 和节点顺序，禁止用“距离最近的站点”推断站序。最近点方法只能作为调试回退，并必须输出警告。

## 5. 站点与停靠逻辑

### 5.1 停靠判定

首版实现（`RouteDriveController`）：**对齐基准是进站段行车方向 `RouteStopDefinition.ApproachForward`**（上一站→本站；首站取首段方向），不是 MBD 站点 `node.direction`——后者指向站台/路侧，35 条可解析公交线中首站方向与首段方向夹角中位数 92.4°，直接拿来对齐会让车辆横在车道上（`airport1` 为 −102° vs 167.001°）。判定条件：水平距离 ≤ `ArrivalRadius`（12 m）、车身 +Z 与 `ApproachForward` 水平夹角 ≤ `HeadingToleranceDegrees`（20°）、`|ForwardSpeed| ≤ StoppedSpeedMs`（0.5 m/s）持续 `StoppedSeconds`（0.5 s）。

满足后控制器置 `DockingReady=true` 并提示开门；**不再自动开门**，由玩家按开门键（`door_toggle`，受 `VehicleDoorSystem` 既有联锁约束：停稳 + 手刹/驻车制动）确认。开门后调用 `RouteSession.ArriveAtStop`，按计划（缺时刻表用 `FallbackDwellSeconds`）停站计时，计时结束自动关门并 `CompleteStop` 推进。HUD 实时显示距离/夹角/速度/保持时间四组判断值与 READY 状态（见 §9）。

该实现用于无头自检和首条线闭环，**尚未**接入 `DoorServicePoint` 与“服务点位于检查半径内”条件（P3 待办）；参数均为 `[Export]`，可与原版录像对照调整。“开门确认”按用户反馈实现；原版是否要求开门才推进尚未直接取证。

错误站已实现：进入目标站之后的任一未服务站点半径时向 `RouteSession` 报错站（拒绝、不推进、不计分），并有 5 s 冷却；冲站（离开目标站区域但未完成停靠）尚未记录。

### 5.2 车门服务点

首版停靠判定使用车辆原点，`DoorServicePoint` **尚未实现**（P3）：需要从车辆模型定位器推导服务点，定位器缺失时使用车型可配置的默认前门坐标。当前停靠判定不依赖该点（服务由玩家开门确认）。

### 5.3 目标站橙色停车区域（active plate，2026-10-22 实现）

原版数据里每个站点有 active/inactive 两套地面站牌（`bus_stop.def` 的 active plate / inactive plate 列，`BusStopDefEntry.ActivePlatePmdPath` / `InactivePlatePmdPath`）。地图区块流生成站点时只构建 inactive 变体，因此激活线路的下一站看不到原版的橙色停车区域。

实现：
- `BusStopSpawner.AttachTo` 在 stop root 上记录 `bus_stop_num`，新增 `SetPlateActive(Node3D stopRoot, bool active)` / `IsPlateActive(Node3D stopRoot)`：按 stopNum 重新查 def，取 `ResolvePlatePmdPath(active)`，替换 `plate_pivot` 下的站牌网格实例（缓存模板，deactivate 换回 inactive）。
- `RouteDriveTestScene._Process` 跟踪 `RouteSession.NextStopIndex`：目标站变化时熄灭上一站、点亮新目标站；任务完成时全部熄灭；区块卸载导致节点释放时跳过，重新流入后自动重亮。
- 地面高度：站点 MBD 节点的 Y 低于路面（`airport1` 站 0/1 节点 y=-0.5，实测路面约 -0.21），active plate 平面若按节点高度放置会被路面深度遮挡。原版材质是 decal（`bus.dif.decal.add.fx`），推测由引擎贴花/深度偏移贴到路面；首版未改材质管线，改为对地面做 `VehicleGroundMask` 射线并抬高 `plate_pivot`（命中点 +0.02 m；无命中回退局部 +0.35 m）。
- 站牌模型构成（`ground_sign_road_active.pmd`，`--stop-plate-probe` 临时探针实测后已删除）：3 个网格 / 2 个材质——4 顶点平面 quad（`bus.dif.decal.add.fx`，`signs_02a.dds` 橙色停车区域 5×15.2 m，法线朝上）+ 两侧竖向发光面（`bus.dif_lum.add.fx`，`signs_01a.dds` 黄色箭头）；inactive 只有 1 个 `bus.dif.a.decal.over.fx` 平面（`ground_title_01`）。材质分类：平面 quad 走 `pbr_decal_add`；竖向发光面 `bus.dif_lum.add.fx` 在原版是 `depth{write:false} + blend(src_alpha, one)`（`x_xxxxx_add.rs`），2026-10-22 起改走新增的 `pbr_emissive_add`——此前落到不透明 `pbr_emissive`，会把贴图 α=0 的黑底画成不透明黑面，导致激活停车区域整块发黑（见 `docs/material-p1-status.md` §3.10）。
- 未做：错站/冲站时的站牌状态、`sun_idx/sky_idx` 到站切换时的站牌联动、原版 `bus_stop_item` transform 消费点（`FUN_0052eee0` 只解析字段）仍未定位；本轮不改地图站点视觉朝向。

### 5.4 站点站亭外观变体（绿色 / 灰色表情，2026-10-24 实现）

原版每个站点模型带两套材质 look，名字分别为 `active` / `inactive`（PMD look 名，`--stop-variant-probe` 临时探针实测后已删除）：

- `active` = 绿色表情站牌：`signs_01a.dds`（绿色笑脸方块 + 绿色 `-- STOP --` 灯条），用于**当前激活线路使用到的站点**。
- `inactive` = 灰色表情站牌：`signs_01b.dds`（灰色方块、X 眼灰脸 + 灰色灯条），用于其余所有站点。

关键数据事实：look 顺序因模型而异（`bus_stop_01a/03a/04a` 的 look0 是 active，`bus_stop_02a/school` 的 look0 是 inactive），不能固定使用 lookIndex 0；必须按 look 名解析。exe 中 `active` / `inactive` 字符串位于 `bus_stop_item` RTTI 附近（VA 0x699c98 / 0x699ca0），但未找到直接立即数引用（推测经表/间接传递），实现以数据 look 名 + 用户描述为准。

实现：
- `PmdFile.GetLookIndex(string name)`：按 look token 名（忽略大小写）返回索引，找不到返回 -1。
- `BusStopSpawner` 新增 `ResolveLookIndex(pmdPath, active)`（缓存每个 PMD 的 active/inactive 索引；请求缺失时回退另一 look，都没有则回退 0），`SetStopActive(Node3D stopRoot, bool active)` / `IsStopActive(Node3D stopRoot)`；`AttachTo` 建站亭时默认使用 `inactive` look（地图无线路上下文，默认灰色），并把状态写入 `model_anchor` 的 `stop_look_active` meta。
- 线路站点外观在**世界加载阶段一次性应用**（2026-10-24 按用户反馈从场景逐帧扫描改为加载期设置，因为“某站是否属于当前线路”在整条线路中是稳定的）：`RouteDriveTestScene` 在创建 `WorldChunkManager` 后、首次 `UpdateStreaming` 前设置 `RouteBusStopIds`（线路站点 stopID 集合）；`OriginSpawnContext.RouteBusStopIds` 随每个 origin 传给 handler，`BusStopOriginHandler.Spawn` 在 `BusStopSpawner.AttachTo` 之后若 `stop.stopID` 属于该集合就调用 `SetStopActive(root, true)`。因此区块首次加载和卸载重载都会在生成时得到正确颜色，无需逐帧扫描或按实例 id 重新追踪；非线路站点保持地图默认 `inactive`（灰色）。`RouteBusStopIds` 必须在首次流加载前赋值（`WorldChunkManager` 注释已注明）。
- 自检新增断言：目标站/所有已加载线路站点为 active、已服务站保持 active、随机的非线路 `bus_stop_*` 节点保持 inactive；`invisible-route-start/end` 等无站亭模型的路线标记跳过（无 look 可切换）。实测输出 `self-test look: bus_stop_5432_199 active=True [initial target look]`、`bus_stop_4305_88 active=False [non-route stop stays gray]`。

截图复核 `recon/stops-look-roadside.png`（及裁剪 `recon/stops-look-roadside-crop.png`）：线路站点为绿色笑脸 + 绿色 `-- STOP --` 灯条，附近非线路站点为灰色站牌。

## 6. 车辆运营功能

### 6.1 输入抽象（已实现，复用）

车辆输入已经拆分为：

- `VehicleInputState`：油门、制动、离合、转向和挡位。
- `VehicleCommandState`：车门、灯光、转向灯、雨刷等离散命令。

`src/vehicle/input/` 已提供 `IVehicleInputSource`、`GodotVehicleInputSource`、`ScriptedInputSource` 与 `WheelInputSource` 预留。线路测试复用脚本输入源和离散命令；设备后端与实物手柄验证单独排期。

独立的 `door_toggle` 已存在，不复用挂车使用的 `rapid_action`。

### 6.2 车门和联锁（已实现，待接站点服务）

`VehicleDoorSystem` 已实现：

- 车辆运动时拒绝开门，并可选生成违规事件。
- 拉起驻车制动后允许开门。
- 车门未关时禁止完成发车。
- 车门状态分为 `Closed`、`Opening`、`Open`、`Closing`。

原始 `.pma` 播放器与车辆 `door_open/door_close` 动画绑定已实现，有动画时使用 PMA 时长，无动画时按 1 s 回退计时。线路逻辑复用权威车门状态，不得依赖视觉动画；需要新增的是 `DoorServicePoint`、站点识别与上下客服务适配。驾驶系统细节见 [driving-simulation.md](driving-simulation.md)。

## 7. 时刻表与乘客

### 7.1 时刻表

将任务数组转换为累计时刻：

```text
计划到站[0] = 0
计划发车[i] = 计划到站[i] + bus_stop_times[i]
计划到站[i] = 计划发车[i-1] + driving_times[i-1]      (i > 0)
```

即 `driving_times[i]` 是**从站 i 到站 i+1 的行驶秒数**，`bus_stop_times[i]` 是**在站 i 的停站秒数**；这与原版 exe 的“在站 i 每帧扣 `driving_times[i] + bus_stop_times[i+1]`”取证一致（`busdriver-exe-recon.md` §3.6）。`airport1` 实测：到站 `[0, 6, 78, 150, 236]`、发车 `[0, 13, 84, 159, 248]`，总计划 248 s ≤ `time_limit` 250 s；若按旧的错位公式（`driving_times[i]` 前移一位）累计为 242 s，与限时不符。

数组长度必须与线路站点数显式校验：存在时输出任务名、字段名、期望长度和实际长度，禁止静默补齐。**缺时间线路**（`driving_times` 与 `bus_stop_times` 同时声明为 0 且无条目）按原版行为处理：`RouteDefinition.TimetableAvailable=false`，`RouteSession` 不进行分段倒计时、不产生晚点罚分；但 `time_limit/bonus_time_limit` 仍参与准点分（recon Q5 确认原版只在 `time_table` 指针为空时抛错，数组为空时倒计时项恒 0）。两个数组只缺一个、声明计数与条目数不符时仍按 `MissionDataException` 失败。缺失/不一致时，输出任务名、字段名、期望长度和实际长度，禁止静默补齐。

早晚点计算使用 `RouteSession` 自身的单调计时，不使用场景帧数或系统时钟。

### 7.2 乘客

首版只模拟数量，不生成角色：

1. 到站时先下车，再上车。
2. `entering_passengers` 作为计划上车量。
3. 首版把 `max_leaving_passengers[i]` 作为该站下车上限（受车上人数限制）；原版运行时消费方式未取证（recon Q8 unknown）。
4. 总人数受 `capacity_sitting + capacity_standing` 限制。
5. 上下客进度在计划停站时间内均匀推进。

如需随机化下车人数，必须使用任务种子，保证测试可复现。

### 7.3 评分（首版，按原版取证实现子集）

`ScoreLedger`（引擎无关）实现原版 `add_score` 的分值表子集与两个 0..1 质量分量：

- 质量分量 `A/B` 每秒各 `+0.002`，夹在 `[0,1]`；显示分 `DisplayedScore=(A+B)/2`，百分比四舍五入。原版 `mission_data+0x68` 的最终总分聚合字段未取证，不以显示分冒充。
- 奖励/罚分累计：到站 `0x05/0x06` `+100`；晚点段 `0x02` `−80`；碰撞 `0x0C` `−100`（质量 `A−0.2/B−0.4`）；交通违规 `0x0E` `−200`（`A−0.1/B−0.05`）；遵守规则 `0x0F` `+30`；里程 `0x14` `+170`。其余事件（`0x00–0x04`、`0x07–0x0D`、`0x15/0x16` 等）当前无运行时触发源，未接入。
- 里程奖励：按车辆速度积分累计里程，累计超过 `1609.344 m` 后**每任务只授予一次**（取文档记录的维度优先级首项 `0x14`，`+170`）；原版维度标志复位点未取证（recon Q4 unknown）。
- 准点分（`time_limit` 250 / `bonus_time_limit` 100 的 airport1 实测）：`L=time_limit`、`B=bonus_time_limit`，缺任一或 `elapsed >= L+B` 为 `0`；否则 `q=clamp((elapsed−L)/B, 0, 1)`，奖励 `= trunc(floor(100·pow(1−q, 1.5) + 0.5))`（recon Q1 实测公式）。
- 结算 `RouteDebriefing` 生成 6 行：乘客数、任务用时（对照计划）、奖励、罚分、准点奖励/`n/a`、显示分百分比。
- 尚未取证、不冒充原版：评级阈值映射（原版常量 `2/20/200/2000`，但入参在函数内未比较）、最终总分聚合字段、里程标志复位点、`entering/max_leaving` 的运行时消费规则。首版不据此宣称评分与原版完全对等。

## 8. 世界加载与车辆生成

线路元数据应在加载 MBD 时一次性提取，不依赖区块内的站点节点是否已生成。

`RouteDriveController` 的加载顺序：

1. 解析任务和线路。
2. 加载 MBD 元数据。
3. 确定任务起点和朝向。
4. 请求起点附近区块及道路碰撞加载完成。
5. 从任务的 `vehicle_data` 生成车辆。
6. 通过射线修正车辆落地点。
7. 将区块流加载跟随目标切换到车辆或车辆相机。
8. 启动线路状态机。

正式模式中，任务车辆、起点或线路无法解析时应中止加载并给出明确诊断，不得静默回退到 `remark1.sii` 或世界原点。开发场景可保留显式的调试覆盖字段。

首版状态（2026-10-21）：`RouteDriveTestScene` 已按 1–8 顺序实现，并通过 `BUSDRIVER_ROUTE_SELFTEST=1` 无头跑通（输出 `RouteDriveTest PASS`，exit 0）。起点区块完成判定复用 `WorldChunkManager.IsPositionLoaded`；任务车辆使用 `vehicle_data` 解析结果，没有 `remark1.sii` 回退路径。交互式（不使用传送式自检）的完整驾驶验收尚未进行。

## 9. HUD 与线路引导

首版 HUD 显示：

- 线路号和当前阶段。
- 下一站名称或 StopId。
- 下一站直线距离。
- 计划到站时间、实际时间和早晚点。
- 车上乘客数和总容量。
- 车门、驻车制动和停靠判定状态。
- 停车准确性判断值（2026-10-22 新增）：距离 / 12 m、车身与进站段方向夹角 / 20°（带 left/right 符号）、速度 / 0.5 m/s、保持时间 / 0.5 s，均带 `[ok]`/`[--]`；满足后显示 `READY - open doors (door key)`（绿色），进入停车区但未满足时为黄色。

当前目标站使用激活站牌和世界标记高亮。在道路连通图尚未完成前，只提供目标方向与距离，不实现可能误导玩家的自动路径折线。

## 10. 实施批次

| 批次 | 内容 | 2026-10-21 状态 / 验收门槛 |
|---|---|---|
| P0 数据调查 | 增加任务和线路转储，确认 Mission、BusLine、BusStop 的关联规则（QuestPoint 经数据验证不参与线路组装） | **已完成（2026-10-21）**：`--dump-missions` 42 条路线 0 错误；`airport1` 5 站关联链 5/5 验证（`node_index` = `BusStop.stopID`）；起点与朝向、数组/资源校验规则已固化，见 §4.2 |
| P1 核心数据 | 引擎无关 SII 文档、Mission loader、RouteAssembler、数组校验和无头测试 | **已完成（2026-10-21）**：`src/core/game/` 无 Godot 引用；`MissionDataTests` 135 项 PASS（真实 airport1 + 合成路线 + 12 类负例 + 缺时间/缺图标规则 + 进站段方向）；`--dump-missions` / `--dump-route` exit 0，错误路径 exit 1 |
| P2 任务启动 | `RouteDriveController`、起点区块加载、任务车辆生成和线路状态机 | **首版已完成（2026-10-21）**：`RouteDriveTestScene` 按 `RouteDefinition` 预加载起点区块、任务环境/车辆、spawn 位姿与流加载；无头自检 `RouteDriveTest PASS`；交互式驾驶验收待补 |
| P3 车辆运营 | 输入源抽象、车门状态、服务点和驻车制动联锁 | 输入/车门/PMA/联锁已完成；首版停靠用车辆原点 + 进站段方向 + `DockingReady` + 玩家开门确认（停站计时结束自动关门），`DoorServicePoint` 仍待实现 |
| P4 站点闭环 | 目标站检测、停靠、上下客、时刻表和下一站 HUD | **首版已完成（2026-10-21）**：12 m/20°/0.5 m/s/0.5 s 停靠条件、先下后上、容量上限、停站计时、错误站拒绝、HUD/结算；冲站与重复触发专项测试待补 |
| P5 完成与加固 | 冲站、错误站、基础评分、重载和区块卸载测试 | 部分完成：评分子集/准点分/里程一次性奖励/结算已实现；冲站、区块卸载回归、评级对等、交互式完整跑线仍未实现 |

本次不重估工期。P0/P1 已完成；P2/P4 首版已实现并通过无头自检；P3 余服务点、P5 余冲站/重载/评分对等。首条公交线仍是 M3 的内部子目标，完整 M3 仍含监狱线、交通与评分对等验收。

## 11. 测试方案

### 11.1 无头测试

- 任务目录：`--dump-missions` 与 `MissionDataTests` 覆盖全部 42 条路线文件解析（39 bus_lane + 3 prison），解析失败为 0；相关代码不引用 Godot。
- 真实数据装配：`airport1` 的 5 站顺序、`StopId`/`StopNum`/MBD 节点索引、位置/朝向、时刻表累计、乘客数组、车辆与 sun/sky 资源全部断言。
- 资源校验：地图、时刻表、车辆 SII、车辆 model/collision、sun/sky 索引缺失或非法时必须报错。
- 合成与负例：`InMemoryVfs` 构造完整最小路线验证正例；12 类负例（data_table 计数、指针未解析、缺 `node_index`、stopID 不存在、节点越界、`driving_times` 长度、prison 控制器、缺 timetable、缺 vehicle、缺 model、坏 camera placement、非法 `sun_idx`）必须抛 `MissionDataException` 且含任务/字段/原因。
- 兼容规则（2026-10-21 新增）：`MissionDataTests` 断言 `airport1` 等 41 条路线进入菜单、缺 `icons` 的 `city3r` 不进 `MissionCatalog.MenuEntries`；缺 `driving_times/bus_stop_times` 的合成路线 `TimetableAvailable=false`、计划时间为 `-1`、不产生倒计时，`city3r` 装配成功；只缺一个时间数组或声明计数/条目数不一致仍抛错。
- 运行时核心（`RouteSessionTests`，89 项 PASS）：`RouteSession` 分段倒计时、晚点只记一次、到站先下后上/容量截断、错误站拒绝不推进、完成结算；`ScoreLedger` 事件分值、质量分、准点分公式（含 275 s→65、300 s→35 曲线点）、里程一次性 `+170`；`airport1` 全程期望 4 次到站、4 段晚点、27 人、奖励 570、罚分 320。
- 首次无头场景验收：`RouteDriveTest.tscn` 自检 `RouteDriveTest PASS`（exit 0），见 §11.2。
- 尚未覆盖：交互式实车驾驶、冲站与重复触发专项、区块卸载/重载状态保持、评级阈值与最终总分聚合、其他 41 条路线运行时。

### 11.2 Godot 开发场景

`scenes/dev/RouteDriveTest.tscn` 已实现（`RouteDriveTestScene` / `RouteDriveController` / `RouteHud`），Inspector 可选择 `MissionId`（默认 `airport1`）。自检命令：

```powershell
$env:BUSDRIVER_ROUTE_SELFTEST=1
& "D:\Application\Godot_v4.6.3-stable_mono_win64\Godot_v4.6.3-stable_mono_win64_console.exe" --headless --path D:\Code\Godot\bus-driver res://scenes/dev/RouteDriveTest.tscn
```

2026-10-21 实测 exit 0、`RouteDriveTest PASS`：5 站顺序推进、结算 6 行（乘客 27、用时 42 s/计划 248 s、奖励 +400、罚分 −0、准点 +100、显示分 8%）。自检以传送方式逐站触发（无真实驾驶），因此里程奖励未触发。

2026-10-22 修正后复测 exit 0、`RouteDriveTest PASS`，并新增自检断言：出生朝向必须等于 `RouteSpawnPose.HeadingDegrees`（`airport1` 为 167.001°，不再是站点 `node.direction` 的 −102°）；`RouteStops` 下不得出现 `plate_*` / `shelter_*` 网格（地图区块流已通过 `BusStopOriginHandler` 生成站点视觉，场景只加路线 beacon），实测 5 个路线标记节点、5 个 beacon、0 个重复站点网格。

2026-10-22 目标站橙色停车区域（active plate）实现后复测 exit 0、`RouteDriveTest PASS`，自检新增断言：出生后目标站（站 1）为 active、起点站为 inactive；逐站推进时新目标站 active、已服务站 inactive（站点已随区块卸载时跳过并打印）；任务完成清除高亮。实测输出 `self-test plate: stop 1 (bus_stop_5432_199) active=True [initial target]`、`stop 0 ... active=False [start stop]`、`stop 2 ... active=True` 等。截图复核 `recon/route-active-plate-ortho2.png`（正交俯视）与 `recon/route-active-plate-close.png`：目标站出现橙色发光停车区域（`signs_02a`）与两侧箭头面（`signs_01a`），站亭/地面标线正常。

2026-10-22 停车确认修复后复测 exit 0、`RouteDriveTest PASS`：自检改为按 `RouteStopDefinition.ApproachHeadingDegrees` 停车（不再用 `node.direction`），等待 `DockingReady` 后断言“未开门 10 帧内不推进”，再 `Doors.Snap(true)` 模拟玩家开门并等待到达/停站/推进；逐站输出 `Boarding at stop #…` 与 plate 切换断言。实测结算：乘客 27、用时 51 s/计划 248 s、奖励 +400、罚分 −0、准点 +100、显示分 10%。`--dump-route airport1` 的站点表新增 `approach` 列（5 站为 167.001° / 167.001° / 21.118° / 91.413° / 1.958°）。截图 `recon/route-dock-hud.png`（`BUSDRIVER_ROUTE_DEBUG_DOCK=1`）显示左上 `Parking: dist 0.0 / 12.0 m [ok] angle 0.0° / 20° [ok]` 与 `speed 0.0 / 0.5 m/s [ok] hold 4.4 / 0.5 s [ok] READY - open doors (door key)`，底部提示需驻车制动后开门（车辆门联锁既有规则）。

2026-10-24 站点站亭绿色/灰色外观（active/inactive look）实现后复测 exit 0、`RouteDriveTest PASS`（Godot 4.8 beta1 控制台；项目已由并发会话升级到 4.8，4.6.3 可执行文件不再能启动该工程）：线路站点 look 在**世界加载阶段一次性应用**——`RouteDriveTestScene` 在首次 `UpdateStreaming` 前把线路 stopID 集合写入 `WorldChunkManager.RouteBusStopIds`，`OriginSpawnContext` 把它传给 `BusStopOriginHandler`，该 handler 在 `BusStopSpawner.AttachTo` 后按集合调用 `SetStopActive`；区块重载在生成时即得到正确颜色。自检新增断言“目标站与所有已加载线路站点 `active`（绿色）、已服务站保持绿色、随机非线路 `bus_stop_*` 保持 `inactive`（灰色）”，实测输出 `self-test look: bus_stop_5432_199 active=True [initial target look]`、`bus_stop_4305_88 active=False [non-route stop stays gray]`；`invisible-route-start`（站 0，无站亭模型）按预期跳过。截图 `recon/stops-look-roadside.png` 与裁剪 `recon/stops-look-roadside-crop.png`：线路站点为绿色笑脸 + 绿色 `-- STOP --` 灯条，旁边非线路站点为灰色站牌；2026-10-24 改为加载期应用后重新截图 `recon/route-look-loadtime.png`（同位置绿色灯条仍在）。临时探针 `--stop-variant-probe` 与 `StopVariantProbe.cs` 已删除。

**站点呈现归属**：站牌（plate）、站亭（model）与 `BusStopZone` 由 `WorldChunkManager` → `BusStopOriginHandler` → `BusStopSpawner` 在区块流加载时生成；`RouteDriveTestScene` 只叠加路线级 beacon（悬于车顶以上，避免穿过车辆），不得再次调用 `BusStopSpawner.AttachTo`，否则同一 origin 会出现两套站点网格（2026-10-22 已修复）。

调试相机（仅开发场景，用于截图取证；不影响正式运行）：

| 环境变量 | 作用 |
|---|---|
| `BUSDRIVER_ROUTE_STOP_MARKERS=0` | 不生成场景内路线标记/beacon（A/B 对比地图自带站点） |
| `BUSDRIVER_ROUTE_CAMERA_POS=x,y,z` + `BUSDRIVER_ROUTE_CAMERA_TARGET=x,y,z` | 用固定调试相机替代车载相机 |
| `BUSDRIVER_ROUTE_CAMERA_ORTHO=1`（可选 `_ORTHO_SIZE`，默认 80） | 正交俯视相机（`RotationDegrees=(-90,0,0)`；画面 up=−Z、right=+X） |
| `BUSDRIVER_ROUTE_CAPTURE=<png>` + `BUSDRIVER_ROUTE_CAPTURE_FRAMES` | 第 N 帧保存截图后退出；`BUSDRIVER_ROUTE_CAPTURE_KEEP=1` 保留窗口 |
| `BUSDRIVER_ROUTE_DEBUG_DOCK=<stopIndex>` | 把车保持在该站进站位姿（用于验证停车准确性 HUD / 截图；不影响正常驾驶） |

已做断言：正确停靠只推进一次、错误站不推进（`RouteSessionTests` 逻辑层 + 场景自检）、上下客不超容量、跑完全线进入结算、出生朝向等于首段方向、场景内无重复站点网格、目标站 active plate 高亮/切换/清除、未开门不推进且开门后推进、自检停车朝向等于 `ApproachHeadingDegrees`、线路站点站亭为 active（绿色）而非线路站点为 inactive（灰色）。

尚未自动验证：不使用调试/传送命令的真实驾驶跑线、行驶中开门拦截（车辆层已有测试但未在场景内断言）、区块卸载/重载后线路状态保持、门联锁与“开门确认”的原版一致性（开门确认按用户反馈实现，原版规则未直接取证）。

## 12. 完成定义

不使用调试命令，从任务加载开始，使用任务指定的车辆，连续跑完一条公交线路，并得到稳定、可复现的到站记录和结算结果。

当前状态（2026-10-21）：仅通过 `BUSDRIVER_ROUTE_SELFTEST` 的传送式自检（见 §11.2），交互式实车驾驶尚未验收，因此**完成定义未达成**；M3 也不因本批运行时首版而标记完成。

实施时应将线路功能按上述批次独立提交，避免与当前地形、道路边界和路口高度相关改动混在同一变更中。
