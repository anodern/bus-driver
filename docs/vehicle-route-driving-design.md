# 车辆与线路驾驶设计方案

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
- 当前无头烟雾测试通过；`bus1.mbd` 包含 279 个站点、3 个 QuestPoint 和 7615 个 Origin。

### 2.2 主要缺口

- `Mission` 只有部分字段在 `Init()` 中加载，线路数组依赖尚未被调用的 `LoadAll()`。
- `BusLineData` 和 `BusLineDataTable` 的 `Init()` 仍为空实现。
- 无头项目排除了 `SiiNunit` 和所有 `units/`，任务解析没有无头测试保障。
- `WorldRegistry` 依赖区块实际生成后才收集 QuestPoint，不能作为线路权威数据源。
- 车辆直接读取 Godot Input，且 `rapid_action` 已用于挂车，不适合继续复用为车门键。

## 3. 分层架构

### 3.1 引擎无关数据与规则层

代码放入 `src/core/game/`，命名空间使用 `BusDriver.Core.Game`。

```text
MissionDefinition
└── RouteDefinition
    ├── SpawnPose
    ├── VehicleSiiPath
    └── RouteStopDefinition[]
        ├── StopId / StopNum / MbdNodeIndex
        ├── FsVec Position / Direction
        ├── PlannedDriveSeconds
        ├── PlannedDwellSeconds
        ├── EnteringPassengers
        └── MaxLeavingPassengers
```

建议核心类型：

| 类型 | 职责 |
|---|---|
| `MissionCatalogLoader` | 通过 `GamePaths.Vfs` 枚举和读取任务 |
| `RouteAssembler` | 关联 Mission、BusLineData、MBD BusStop 和 QuestPoint |
| `RouteSession` | 管理线路运行状态机 |
| `TimetableEvaluator` | 计算计划到达、计划发车及早晚点 |
| `PassengerLedger` | 维护上车、下车、载客量和容量 |
| `DrivingEventLedger` | 记录冲站、开门行车、错误站等事件 |

核心逻辑不得持有 `Node3D`、`Area3D` 或 Godot `Vector3`，世界坐标统一使用 `FsVec`。

### 3.2 Godot 运行时适配层

代码放入 `src/game/`，命名空间使用 `BusDriver.Game`。

| 类型 | 职责 |
|---|---|
| `RouteDriveController` | 任务加载、地图初始化、车辆生成、线路推进 |
| `StopDetectorAdapter` | 将 `BusStopZone` 事件转换为纯逻辑事件 |
| `StopServiceController` | 处理停稳、车门、上下客和发车联锁 |
| `RouteStopPresentation` | 切换站牌激活状态和世界标记 |
| `RouteDriveHud` | 显示下一站、距离、时间、乘客和车门状态 |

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
- MBD `QuestPoint`：任务名与任务节点。
- `bus_stop.def`：站点模型、站牌和检查半径。

### 4.2 组装规则

P0 数据调查阶段先增加：

```powershell
dotnet run --project tools/BusDriver.Smoke -- --dump-missions
dotnet run --project tools/BusDriver.Smoke -- --dump-route <mission-id>
```

在确认 `BusLineData.node_index`、QuestPoint 和 BusStop 的真实关联规则后再固化 `RouteAssembler`。

正式线路必须使用原始任务中的 ID、Token 和节点顺序，禁止用“距离最近的站点”推断站序。最近点方法只能作为调试回退，并必须输出警告。

## 5. 站点与停靠逻辑

### 5.1 停靠判定

首版采用可配置条件：

- 车辆进入当前目标 `BusStopZone`。
- 车门服务点位于站点检查半径内。
- 车身与站点方向误差小于约 20°。
- 绝对速度低于 `0.3 m/s`，持续至少 `0.5 s`。
- 拉起驻车制动后允许开门。

上述阈值应放入可配置的 `StopServiceRules`，以便与原版录像对照调整。

错误站只生成提示或违规事件，不能推进线路。离开目标站区域但未完成停靠时记为冲站。

### 5.2 车门服务点

车辆上新增 `DoorServicePoint`，停靠判定使用该点而不是车辆原点。不同长度和前悬的车型因此可以使用同一套站点规则。

优先从车辆模型定位器推导服务点；定位器缺失时使用车型可配置的默认前门坐标。

## 6. 车辆运营功能

### 6.1 输入抽象

将车辆输入拆分为：

- `VehicleInputState`：油门、制动、离合、转向和挡位。
- `VehicleCommandState`：车门、灯光、转向灯、雨刷等离散命令。

在 `src/vehicle/input/` 实现 `IVehicleInputSource` 和首个 `GodotVehicleInputSource`，使 `VehicleController` 不再直接读取 Godot Input。后续的手柄和方向盘可通过替换输入源接入。

首版必须新增独立的 `door_toggle` 输入，不复用挂车使用的 `rapid_action`。

### 6.2 车门和联锁

首版实现：

- 车辆运动时拒绝开门，并可选生成违规事件。
- 拉起驻车制动后允许开门。
- 车门未关时禁止完成发车。
- 车门状态分为 `Closed`、`Opening`、`Open`、`Closing`。

`animated_model` 已经被加载到 `AnimatedParts`，但当前没有真正的原始模型动画播放器。首版先实现权威的逻辑车门状态和简单 Tween 表现，后续再接原始动画格式。线路逻辑只能依赖车门状态，不得依赖视觉动画。

## 7. 时刻表与乘客

### 7.1 时刻表

将任务数组转换为累计时刻：

```text
计划到站[i] = 上一站计划发车 + driving_times[i]
计划发车[i] = 计划到站[i] + bus_stop_times[i]
```

数组长度必须与线路站点数显式校验。缺失或不一致时，输出任务名、字段名、期望长度和实际长度，禁止静默补齐。

早晚点计算使用 `RouteSession` 自身的单调计时，不使用场景帧数或系统时钟。

### 7.2 乘客

首版只模拟数量，不生成角色：

1. 到站时先下车，再上车。
2. `entering_passengers` 作为计划上车量。
3. `max_leaving_passengers` 的确切语义在 P0 数据调查中确认。
4. 总人数受 `capacity_sitting + capacity_standing` 限制。
5. 上下客进度在计划停站时间内均匀推进。

如需随机化下车人数，必须使用任务种子，保证测试可复现。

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

| 批次 | 内容 | 预计 |
|---|---|---:|
| P0 数据调查 | 增加任务和线路转储，确认 Mission、BusLine、QuestPoint 和 BusStop 的关联规则 | 2–3 天 |
| P1 核心数据 | 引擎无关 SII 文档、Mission loader、RouteAssembler、数组校验和无头测试 | 4–6 天 |
| P2 任务启动 | `RouteDriveController`、起点区块加载、任务车辆生成和线路状态机 | 4–6 天 |
| P3 车辆运营 | 输入源抽象、车门状态、服务点和驻车制动联锁 | 3–5 天 |
| P4 站点闭环 | 目标站检测、停靠、上下客、时刻表和下一站 HUD | 5–7 天 |
| P5 完成与加固 | 冲站、错误站、基础评分、重载和区块卸载测试 | 3–5 天 |

单人约 4–6 周可以完成稳定的公交线路垂直切片。前两周的阶段目标是得到“指定车辆沿一条线路逐站驾驶”的内部版本。

## 11. 测试方案

### 11.1 无头测试

- 所有 Mission 都能解析，且相关代码不引用 Godot。
- Mission 指定的地图和车辆资源在 VFS 中存在。
- RouteStop 的 `StopId`、节点索引和数组长度合法。
- 时刻表累计、上下客、容量和状态转换可重复验证。
- 错误站、冲站和重复触发不会推进站序。

### 11.2 Godot 开发场景

新增 `scenes/dev/RouteDriveTest.tscn`，验证：

- 可在 Inspector 选择任务 ID。
- 当前目标站牌高亮。
- 正确停靠后只能推进一次。
- 错误站不推进任务。
- 行驶中不能开门。
- 上下客数量不超过车辆容量。
- 区块卸载和重新加载不丢失线路状态。
- 跑完全线后进入结算状态。

## 12. 完成定义

不使用调试命令，从任务加载开始，使用任务指定的车辆，连续跑完一条公交线路，并得到稳定、可复现的到站记录和结算结果。

实施时应将线路功能按上述批次独立提交，避免与当前地形、道路边界和路口高度相关改动混在同一变更中。
