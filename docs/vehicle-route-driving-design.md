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

- `src/core/game/` 数据层已实现：任务目录扫描、`airport1` 线路装配、数组/资源/引用校验、`--dump-missions` / `--dump-route airport1` 与 `MissionDataTests`（123 项）。运行时核心也已实现：`RouteSession`（状态机、分段倒计时、乘客上下车、错误站拒绝）、`ScoreLedger`（原版事件子集、质量分、准点分、里程奖励）、`RouteDebriefing`（结算行）。
- Godot 适配层已实现首版：`RouteDriveTestScene`（按 `RouteDefinition` 加载地图/车辆/spawn/环境/站点/流加载）、`RouteDriveController`（逐帧推进、停靠检测、自动开关门/停站计时、错误站提示、结算）、`RouteHud`（线路/下一站/时刻表/乘客/车门/评分/结算面板），场景 `scenes/dev/RouteDriveTest.tscn`。
- 仍未实现：选关/线路列表菜单 UI（`MissionCatalog.MenuEntries` 已就绪）、正式结算/任务选择 UI、音频、AI 交通、监狱线数据管线与玩法；`DoorServicePoint` 与驻车制动联锁停靠、冲站记录、评级阈值映射、交互式（非自检）实车驾驶验收；任务状态跨区块卸载保留只由引擎无关 `RouteSession` 结构保证，尚未做卸载/重载回归。
- 监狱线 `prison_mission_ctrl` 数据管线未实现，`RouteAssembler` 对此显式报“控制器类型未实现”。
- `WorldRegistry` 依赖区块实际生成后才收集 QuestPoint，不能作为线路权威数据源（数据层已验证不需要它）。

## 3. 分层架构

### 3.1 引擎无关数据与规则层

代码放入 `src/core/game/`，命名空间使用 `BusDriver.Core.Game`。

```text
MissionCatalogEntry（任务目录行）
└── RouteDefinition（RouteAssembler 产物）
    ├── RouteSpawnPose（首站节点 position + direction，含来源说明）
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
| `StopDetectorAdapter` / `StopServiceController` | 首版由 `RouteDriveController` 内联实现（半径+朝向+静止判定、自动开关门与停站计时）；服务点与联锁拆分待 P3 |
| `RouteStopPresentation` | 首版由 `RouteDriveTestScene` 的站牌 + 自建 beacon 完成；站牌激活状态待补 |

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
- 起点/朝向：route 与 mission SII 均无 spawn/start/position 字段；取**首站解析出的 MBD 节点** `position` 与归一化 `direction` 作为出生位姿。`bus_stop_cameras[0]` 是距首站节点 18.012 m 的站台电影机位，不是车辆位姿；首站 `node.direction` 与到下一站直线方向相差 90.999°，不按“下一站方向”或“最近站点”推断。
- 数组校验（全部显式报错，不做补齐/回退）：`driving_times` / `bus_stop_times` / `entering_passengers` / `max_leaving_passengers` / `bus_stop_cameras` 的声明计数与条目数、条目数与站数必须一致；`passengers` 允许条目数≠站数（缺项记为空，非空模型路径必须经 VFS 存在）；`icons` 是任务级数组（`airport1` 4 条），不参与站数校验。
- 资源校验：地图 `/map/<map_name>.mbd`、时刻表、任务车辆（枚举 `vehicle/**/*.sii` 后按 unit 名忽略大小写唯一匹配）、车辆 `model` / `collision`、`sun_idx` / `sky_idx` 均必须存在；缺失时抛出 `MissionDataException(任务, 字段, 原因)`，CLI 以 exit 1 结束。
- 仍未实现：区块预加载、任务车辆生成与运行时推进（P2 起）。

正式线路必须使用原始任务中的 ID、Token 和节点顺序，禁止用“距离最近的站点”推断站序。最近点方法只能作为调试回退，并必须输出警告。

## 5. 站点与停靠逻辑

### 5.1 停靠判定

首版实现（`RouteDriveController`）：水平距离 ≤ `ArrivalRadius`（12 m）、车身 +Z 与站点 `Forward` 水平夹角 ≤ `HeadingToleranceDegrees`（20°）、`|ForwardSpeed| ≤ StoppedSpeedMs`（0.5 m/s）持续 `StoppedSeconds`（0.5 s）后服务该站；到达即用 `VehicleDoorSystem.Snap(true)` 开门，停站计时结束 `Snap(false)` 关门并推进。该实现用于无头自检和首条线闭环，**尚未**接入 `DoorServicePoint`、驻车制动联锁与“服务点位于检查半径内”条件（P3 待办）；参数均为 `[Export]`，可与原版录像对照调整，不是已验证的原版规则。

错误站已实现：进入目标站之后的任一未服务站点半径时向 `RouteSession` 报错站（拒绝、不推进、不计分），并有 5 s 冷却；冲站（离开目标站区域但未完成停靠）尚未记录。

### 5.2 车门服务点

首版停靠判定使用车辆原点，`DoorServicePoint` **尚未实现**（P3）：需要从车辆模型定位器推导服务点，定位器缺失时使用车型可配置的默认前门坐标。当前自动停站服务不依赖该点。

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

当前目标站使用激活站牌和世界标记高亮。在道路连通图尚未完成前，只提供目标方向与距离，不实现可能误导玩家的自动路径折线。

## 10. 实施批次

| 批次 | 内容 | 2026-10-21 状态 / 验收门槛 |
|---|---|---|
| P0 数据调查 | 增加任务和线路转储，确认 Mission、BusLine、BusStop 的关联规则（QuestPoint 经数据验证不参与线路组装） | **已完成（2026-10-21）**：`--dump-missions` 42 条路线 0 错误；`airport1` 5 站关联链 5/5 验证（`node_index` = `BusStop.stopID`）；起点与朝向、数组/资源校验规则已固化，见 §4.2 |
| P1 核心数据 | 引擎无关 SII 文档、Mission loader、RouteAssembler、数组校验和无头测试 | **已完成（2026-10-21）**：`src/core/game/` 无 Godot 引用；`MissionDataTests` 123 项 PASS（真实 airport1 + 合成路线 + 12 类负例 + 缺时间/缺图标规则）；`--dump-missions` / `--dump-route` exit 0，错误路径 exit 1 |
| P2 任务启动 | `RouteDriveController`、起点区块加载、任务车辆生成和线路状态机 | **首版已完成（2026-10-21）**：`RouteDriveTestScene` 按 `RouteDefinition` 预加载起点区块、任务环境/车辆、spawn 位姿与流加载；无头自检 `RouteDriveTest PASS`；交互式驾驶验收待补 |
| P3 车辆运营 | 输入源抽象、车门状态、服务点和驻车制动联锁 | 输入/车门/PMA/联锁已完成；首版停靠用车辆原点 + `Doors.Snap` 自动开关门，`DoorServicePoint` 与驻车制动联锁仍待实现 |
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

已做断言：正确停靠只推进一次、错误站不推进（`RouteSessionTests` 逻辑层 + 场景自检）、上下客不超容量、跑完全线进入结算。

尚未自动验证：不使用调试/传送命令的真实驾驶跑线、行驶中开门拦截（车辆层已有测试但未在场景内断言）、区块卸载/重载后线路状态保持、当前目标站牌高亮（已有 beacon，仅人工可见，未进入自检断言）。

## 12. 完成定义

不使用调试命令，从任务加载开始，使用任务指定的车辆，连续跑完一条公交线路，并得到稳定、可复现的到站记录和结算结果。

当前状态（2026-10-21）：仅通过 `BUSDRIVER_ROUTE_SELFTEST` 的传送式自检（见 §11.2），交互式实车驾驶尚未验收，因此**完成定义未达成**；M3 也不因本批运行时首版而标记完成。

实施时应将线路功能按上述批次独立提交，避免与当前地形、道路边界和路口高度相关改动混在同一变更中。
