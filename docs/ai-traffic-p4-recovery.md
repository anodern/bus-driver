# AI 交通 P4：事故车恢复行驶（B 方案 + 回车道机动）

> 状态：已实现并通过回归（2026-11-11）。
> 起因：用户要求「AI 车辆被碰撞后，一段时间若没被阻挡就自动恢复行驶」（m00806），
> 并进一步要求「被撞偏移较多时也要能自动驾驶回到近处的车道后再恢复行驶，并且支持倒车等操作」（m00897）。
> 相关文档：`docs/ai-traffic-p4-integration.md` §2.6（物理接管）、`docs/ai-traffic-p4-physics.md`（壳/桥接契约）、
> `docs/ai-traffic-p4-director-policy.md`（人口政策）。

## 1. 问题与约束

P4 的事故接管是**单向**契约：

- `src/traffic/TrafficPhysicsShell.cs` 的壳一旦检测到非地面接触就 `EnterPhysicsOwned()`：
  关 `CustomIntegrator`、恢复重力、换接触摩擦、交给 Jolt 解算。
- `src/core/traffic/simulation/TrafficWorld.cs` 的 `ApplyStructure()` 收到 `IncidentRequest` 后把车辆
  `State = Incident`，注释写明「Latching is permanent for the lifetime of this TrafficId; nothing ever returns to the sim」，
  `BuildOccupancy()` 又把事故车当成**静止 span**（速度为 0）留在原车道上。
- 结果：一辆被撞的车会永久占着车道当路障，后面的 AI 排队，直到 Director 按
  `IncidentDespawnDistance`（默认 650 m）把整辆车回收；玩家看到的是「残骸躺在那不动 / 后面的车全堵住」。

因此「恢复行驶」必须同时解决两件事：

1. **核心模拟**要能接受"这辆事故车回来"（un-latch rejoin），否则没有任何恢复路径；
2. **残骸可能已经离开车道**（被撞飞几米、停在人行道/对向车道/路边），要先把车弄回本车道，
   而且要支持**倒车/三点掉头**这类低速机动——AI 车没有车辆动力学（壳是运动学的），
   所以回车道只能是脚本化的运动学位姿序列。

## 2. 方案选择

| 方案 | 做法 | 结论 |
|---|---|---|
| A. 回收 + 重生 | 延时后 `RequestRecycle` 残骸，在最近车道点 `World.Spawn` 一辆新车 | 零核心改动，但玩家眼前"残骸消失 + 车道跳出一辆新车"，且不是同一辆车 |
| **B. un-latch rejoin** | 核心新增 `RejoinRequest`，把同一辆车从 `Incident` 改回 `Active` | **采用**：同一辆车继续跑，语义正确；核心契约改动可控（一个请求数组 + 一个状态转换） |
| C. 运动学拖回动画 | 恢复时把壳切回运动学，在 0.8–1.5 s 内把位姿插值到车道点 | 观感最"顺"，但运动学壳扫过其它碰撞体会误触发锁存/穿模，复杂度与风险最高 |

最终实现 = **B + 运动学回车道机动**：先把残骸（仍是 `PhysicsOwned`）切成运动学壳，
沿规划好的前进/倒车轨迹开回本车道，到点后 `ExitPhysicsOwned` + `RejoinRequest` 交还车道模拟。

## 3. 数据流

```
壳锁存（IncidentTakeover）
   ↓  Director: car.Incident=true, IncidentSeconds 计时
等待门槛（延时 / 停稳 / 最近无接触 / 直立 / 横向偏差）
   ↓
TrafficRecoveryPlanner.TryPlan(残骸轮平面位姿 → 车道目标位姿)
   ↓  混合 A*：{前进, 倒车} × {-maxSteer, 0, +maxSteer}
逐 tick 执行运动学位姿（TryApplyPoseCommand + clearance 查询，被挡 0.5 s 放弃/重试）
   ↓
ExitPhysicsOwned（壳回运动学：CustomIntegrator=true、friction=0、CanSleep=false）
   ↓
TrafficTickInput.Rejoins[] → TrafficWorld.Rejoin()（State=Active、发 Rejoined 事件）
   ↓  Director 下一 tick 看到 CollisionTakeover flag 已清 → Incident=false，恢复正常车流
渲染 ResumeLaneControl（0.25 s 从残骸位姿过渡到车道位姿）
```

## 4. 核心改动（`src/core/traffic/`）

### 4.1 `TrafficTypes.cs`

```csharp
public struct RejoinRequest {
    public TrafficId Id;
    public int LaneId;   // 目标车道
    public float S;      // 车辆中心纵向位置（米）
    public float Speed;  // 交还时的速度（当前实现恒 0）
}

public enum TrafficEventKind { … Rejoined = 8 }

public struct TrafficTickInput {
    public IncidentRequest[] Incidents; public int IncidentCount;
    public RejoinRequest[] Rejoins;     public int RejoinCount;
    …
}
```

### 4.2 `TrafficWorld.cs`

`ApplyStructure()` 在 incidents 之后、pending despawns 之前处理 `Rejoins`：
无效 id / 找不到 / `State != Incident` 计入 `StaleRequests` 并跳过；否则 `Rejoin(slot, lane, s, speed)`：

- 校验 lane 范围、`LaneUsable`、`laneLength > length`；
- `centre = clamp(s, halfLength, laneLength − halfLength)`、`frontS = centre + halfLength`；
- `State = Active`、`Flags = TrafficPoseFlags.Lane`、`Speed = SanitizeSpeed(speed, MaxSpeed)`、`Accel = 0`；
- 重建 `FrontLane/FrontS`、`PrevLaneHint = -1`、`IntentSuccessor = ChooseSuccessor(...)`、清路口/candidate 状态；
- `ComputePose()` 重算 `Centre*/Position/Forward`；
- `Emit(TrafficEventKind.Rejoined, id, lane, centre, 0)`。

> 注意：核侧**不做间距校验**（事故车的旧 span 仍占着原车道，无法简单判断目标点是否被占）。
> 间距安全由 Director 的门槛与 planner 的 clearance 查询保证（见 §6 限制第 3 条）。

## 5. 回车道规划器（`src/core/traffic/recovery/TrafficRecoveryPlanner.cs`）

纯核心（无 Godot 依赖，进 smoke 单测）。输入起点/终点位姿（位置 + 航向），
输出 `RecoveryTrajectory`（多个 `RecoveryPrimitive`：挡位 + 转向角 + 距离）。

- **状态**：`(x, z, heading, gear)`；**动作**：`{Forward, Reverse} × {-maxSteer, 0, +maxSteer}`。
- **积分**：每动作按 `StepMeters=1.25 m` 分割，内部 0.25 m 小步用**中点航向**沿圆弧积分
  （`IntegrateArc`，自行车模型，`wheelbase` 由 Director 传 `max(2, BodySize.Z*0.55)`）。
- **代价**：距离 ×（倒车 `ReverseCostFactor=1.35`）+ 转向 `SteerCostFactor=0.1` × 距离 + 换挡
  `GearSwitchCostMeters=2.5`；**启发**：平面距离 + 0.8 × |Δheading|。
- **去重**：`CellKey`（20 bit 网格 × 9 bit 朝向 × 挡位）打包进 `Dictionary<long, float>`；
  节点上限 `MaxExpandedNodes=4000`、单次规划 `MaxSteps=48`。
- **到达判据**：位置容差 `GoalPositionTolerance=0.45 m`、航向容差 `GoalHeadingToleranceRadians=0.20 rad`。
- **重建**：合并同挡位同转角的连续段，再逐段积分采样（`SampleStepMeters=0.25 m`），
  采样端点收敛到规划节点坐标，保证执行时终点不会漂。
- 默认最大前轮转角 `DefaultMaxSteerRadians=0.62 rad`（≈35.5°）。
- 辅助：`NormalizeAngle`、`AngleDelta` 公开；`RecoveryTrajectory.SampleAt(distance, out position, out forward, out gear)`
  按弧长插值（越界自动 clamp），供 Director 每 tick 取目标位姿。

## 6. Director 状态机（`src/traffic/TrafficDirector.cs`）

事故车在 `SyncCars` 里走 incident 分支：记录 `IncidentLane`（冻结 `pose.LaneId`）、累计 `IncidentSeconds`，
非 `RejoinPending` 时继续渲染残骸（含视觉贴地）并调用 `UpdateIncidentRecovery`。

### 6.1 起步门槛（全部满足才规划）

| 条件 | 参数（默认） |
|---|---|
| 距锁存已过延时 | `RecoverDelaySeconds = 4 s` |
| 壳线速度足够小 | `RecoverMaxSpeedMs = 0.5 m/s` |
| 壳角速度足够小 | `RecoverMaxAngularSpeed = 1.0 rad/s` |
| 最近一段时间没有被挡住（壳侧统计非地面接触） | `RecoverClearSeconds = 1 s`（`OwnedBlockedFrames/LastOwnedBlockedFrame`） |
| 车体近似直立 | `(rotation * Up).Y ≥ 0.85`（翻车不自动恢复） |
| 残骸投影到本车道的横向偏差 | `RecoverMaxLateralMeters = 12 m` |

另外每辆车最多尝试 `RecoverMaxAttempts = 3` 次；次数用尽且锁存已 `RecoverGiveUpDespawnSeconds = 45 s`
就按老逻辑回收残骸（并计 `RecoveryGiveUpRecycles`）。

### 6.2 规划

1. 用事故前的冻结车道 `IncidentLane`（或 `pose.LaneId`）做 `LaneTable.TryProject`，得到 `s/lateral`；
2. 目标点 = 本车道 `clamp(s, halfLength, laneLength − halfLength)` 处的车道帧；
3. 规划在**轮平面**里做：起点 = 刚体原点 + `WheelClearance`（壳盒不含轮子，刚体原点沉在路面下一个轮腔），
   终点就是车道位姿，所以 rejoin 交还时不会跳一下；
4. 起点位姿先过 `IsRecoveryPoseClear`（残骸不能嵌在建筑/别的车里）；
5. `TrafficRecoveryPlanner.TryPlan(...)`，失败计 `RecoveryPlanFailures` 并按次数上限重试；
6. 成功则 `TryExitPhysicsOwned`（机动必须在运动学壳上执行；仍 `PhysicsOwned` 的壳会拒绝位姿命令），
   计 `RecoveryPlannedTotal`、`RecoveryManeuverSegments += trajectory.Count`。

### 6.3 执行

每 tick 按剩余距离做梯形限速（`RecoverManeuverSpeedMs = 2 m/s`，加速 2 m/s²、收尾制动 1.2 m/s²），
`SampleAt` 取位姿 → 地面射线贴路 → `IsRecoveryPoseClear`（被挡累计 0.5 s 就 abort 重试）→
`TryApplyPoseCommand`（同 generation）→ 渲染池按计划位姿摆模型（同 tick 更跟手）。
轨迹跑完 `CompleteRecovery`：终点投影回本车道得 `S`，确保已退出物理接管、
写 `_rejoins[]`（下一 tick 随 `TrafficTickInput` 交给核）、`ResumeLaneControl(0.25 s)` 过渡渲染、
置 `RejoinPending`。

### 6.4 完成判定

Director 下一 tick 在 `SyncCars` 里发现 `RejoinPending && (pose.Flags & CollisionTakeover) == 0`
→ `Incident = false`、恢复 `Lane = RecoveryLane`、补 `LaneOccupants`、释放事故区块租约、
`RecoveryCompletedTotal++`，打印 `recovery complete … (driver resumes lane simulation)`。

### 6.5 参数与环境变量

`TrafficDirector` 上的导出参数：`RecoveryEnabled=true`、`RecoverDelaySeconds=4`、`RecoverClearSeconds=1`、
`RecoverMaxSpeedMs=0.5`、`RecoverMaxAngularSpeed=1`、`RecoverManeuverSpeedMs=2`、`RecoverBlendSeconds=0.25`、
`RecoverMaxAttempts=3`、`RecoverMaxLateralMeters=12`、`RecoverGiveUpDespawnSeconds=45`。
环境变量 `BUSDRIVER_TRAFFIC_RECOVER=0`（或 `false`）关闭整个恢复流程（回到"永久残骸"的旧行为）。

诊断计数：`RecoveryPlannedTotal`、`RecoveryManeuverSegments`、`RecoveryPlanFailures`、`RecoveryBlockedAborts`、
`RecoveryCompletedTotal`、`RecoveryGiveUpRecycles`、`ActiveRecoveryCount`；
桥接侧 `OwnedExitCount`、`RecoveryPoseUnclearCount`；壳侧 `PhysOwnedExits`、`OwnedBlockedFrames`、
`LastOwnedBlockedFrame`。

## 7. 壳 / 桥接 / 渲染契约

### 7.1 `TrafficPhysicsShell.ExitPhysicsOwned()`

把同一个 `RigidBody3D` 从动力学接管切回车道运动学：`PhysicsOwned = false`、`PendingIncident = null`、
清目标位姿、`CustomIntegrator = true`、`CanSleep = false`、接触材质换回 `friction=0`、速度清零、`Sleeping = false`，
`PhysOwnedExits++`。与 `EnterPhysicsOwned()` 完全对称；**只有 Director 在规划成功/收尾兜底时调用**。
接管期间的非地面接触帧由 `OwnedBlockedFrames/LastOwnedBlockedFrame` 记录（每物理帧最多一次），
供"最近是否还被挡住"判定。

### 7.2 `TrafficPhysicsBridge`

- `bool TryExitPhysicsOwned(int id, int generation)`：代次必须匹配，成功 `OwnedExitCount++`；
  二次退出/错代次返回 false（防止旧代次误重连新壳）。
- `bool IsRecoveryPoseClear(TrafficModelInfo info, in TrafficPoseSnapshot pose, int ownShellId, out string reason)`：
  以壳盒做 shape query（`BoxShape3D`、抬高 `RecoveryClearanceLiftMeters=0.06 m`），
  mask = `Road|Terrain|Vehicle|Traffic`，`Exclude` 自身 RID；**忽略** `Road` 层与命名 `terrain_*` 的地面命中
  （轮平面位姿本来就贴地），只把建筑/车辆/其它交通壳算阻挡；失败计 `RecoveryPoseUnclearCount` 并给出原因。
- `TrafficShellState` 新增 `OwnedBlockedFrames`、`LastOwnedBlockedFrame`（只读诊断）。

### 7.3 `TrafficRenderPool.ResumeLaneControl(int serialId, float blendSeconds = 0.25f)`

把视觉从"物理驱动"切回"车道驱动"：记录当前 `Root.GlobalTransform` 为 `BlendFrom`、清 `DrivenByPhysics`、
`HasPose = false`；`_Process` 的插值结束后用 smoothstep `t²(3−2t)` 从残骸位姿混到车道目标，
过渡完成自动清 `BlendActive`。这样 rejoin 瞬间不会从残骸位置瞬移到车道点。

## 8. 回归与实测

| 测试 | 结果 |
|---|---|
| `dotnet run --project tools/BusDriver.Smoke -- --traffic-recovery-tests` | `TrafficRecoveryPlannerTests PASS: 28/28 checks`（直行/倒车退出/肩部→车道掉头/横向偏移/纯朝向/已在目标/不可达拒绝/确定性/采样连续性…；掉头用例 `distance=22.00 m`、4 段、末位姿 `(-0.27, 10.15)`） |
| `--traffic-sim-tests` | `TrafficSimulationTests PASS: 124/124`（新增 `TestIncidentRejoin`：锁存→rejoin→Active/flags 清/位姿落车道/单事件/二次 rejoin 被拒/恢复行驶/随后可正常回收） |
| `scenes/dev/TrafficPhysicsBridgeTest.tscn` | `checks=81 failed=0`：新增 **T11**（13 checks）——锁存期间命令被拒、错代次退出被拒、`TryExitPhysicsOwned` 成功（phase=Kinematic、friction 回到 0.000、`CustomIntegrator=true`、`CanSleep=false`）、`OwnedExitCount/PhysOwnedExits=1`、二次退出被拒、退出后同代次命令重新生效（z→6.0）、`OwnedBlockedFrames/LastOwnedBlockedFrame` 可读（1/814）、渲染 `ResumeLaneControl(0.2 s)` 收敛到车道位姿 |
| `scenes/dev/TrafficIntegrationTest.tscn` | `PASS checks=100`：接管后把残骸**物理推离车道**（2500 kg 探针侧推，`lateralAfter=-1.02 m`，投影 lane=2742），调小恢复延时后实测 `recovery planned id=48 ambulance lane=2742 lateral=-1.0 m distance=5.0 m segments=4 attempts=1` → `recovery complete id=48 lane=2742 s=62.9`，`completed=1 incidentCars=0 frames=217`、`maxActiveRecovery=1`、机动段 `0→4`、rejoin 后 44 帧内重新起步、240 帧内位移 0.53 m |
| 既有回归 | `TrafficPhysicsRealMapTest` 36、`TrafficCollisionTest`(P0) 44、`TrafficChunkBridgeTest` 37、`TrafficAssetTest`、`RouteDriveTest` 自检（traffic attached / live=8）全 PASS；`dotnet build "Bus Driver.csproj"` 0 errors |

## 9. 已知限制

1. **机动是运动学脚本**，不是车辆动力学：转向/速度不受轮胎、发动机约束，只用于"低速把车弄回车道"；
   因此限速 2 m/s、且只在停稳后执行，不做高速追车/漂移。
2. **只认冻结车道**：用事故前 `pose.LaneId` 投影，不做 `FindNearestLane`，避免掉头到对向/逆行车道；
   横向偏差 > 12 m（被撞飞太远）或投影失败则放弃，留给 45 s/3 次上限后的回收。
3. **rejoin 不做间距校验**：目标 `S` 处若恰好有车，核侧会在一帧内出现几何重叠，
   由跟随/紧急减速逻辑消化（实测推离车道场景未出现）；如要严格，可给 `RejoinRequest` 加 gap check
   （类似 `SpawnRequest.SkipGapCheck`）。
4. **翻车/侧躺不自动扶正**：直立判据 `up.Y ≥ 0.85`，不满足就一直等到回收（`RecoverGiveUpDespawnSeconds`）。
5. **clearance 是盒近似**：`IsRecoveryPoseClear` 只看壳盒是否与建筑/车辆/交通壳相交，
   不检查车轮悬空、不做法线对齐；坡面/台阶边缘按 0.06 m 抬高近似。
6. **rejoin 后速度恒 0**：交还瞬间车辆静止，由核侧从 0 加速；玩家若紧跟其后，会被急刹的 AI 车挡住。
7. 恢复过程会短暂把壳切成运动学（`PhysicsOwned=false`），期间若被另一辆车撞到不会锁存，
   而是按位姿命令"顶着走"；这是为了机动可控有意的取舍。

## 10. 复跑命令

```powershell
dotnet build "Bus Driver.csproj" -v:q -nologo
dotnet run --project tools/BusDriver.Smoke -- --traffic-recovery-tests
dotnet run --project tools/BusDriver.Smoke -- --traffic-sim-tests

$godot = 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe'
& $godot --path . --headless --fixed-fps 60 scenes/dev/TrafficPhysicsBridgeTest.tscn
& $godot --path . --headless --fixed-fps 60 scenes/dev/TrafficIntegrationTest.tscn
& $godot --path . --headless --fixed-fps 60 scenes/dev/TrafficPhysicsRealMapTest.tscn
```

集成测试的恢复段依赖"把残骸推离车道"的探针：`RunRecoveryAsync()` 会先移除撞车探针、等残骸停稳，
再用 2500 kg 侧推探针把车推出去，然后调小 `RecoverDelaySeconds/RecoverClearSeconds` 观察恢复。
