# P4 物理桥接：AI 车有限质量壳 + `_IntegrateForces` 碰撞接管

> task-7 交付物。实现：`src/traffic/TrafficPhysicsBridge.cs`、`src/traffic/TrafficPhysicsShell.cs`；
> 无头回归：`scenes/dev/TrafficPhysicsBridgeTest.tscn` + `src/traffic/dev/P4/Physics/TrafficPhysicsBridgeTestScene.cs`。
> 前置结论（已冻结）：`docs/ai-traffic-p0-collision.md`。任务设计：`docs/ai-traffic-p4-bridge.md` §4。

## 0. 一句话结论

P0 实测确认的唯一合法接管路线已在生产类里实现：**车道运动学阶段用 `CustomIntegrator=true` 屏蔽默认重力/阻尼，
每个物理步在 `_IntegrateForces` 里写目标位姿+速度；同一回调入口先读 `GetContactCount()/GetContactImpulse()`，
一旦有接触立即锁存 `PhysicsOwned`、本帧起不再写任何位姿/速度、同时置 `CustomIntegrator=false`（同一 body/shape/mass/惯量，
不重建不二次接管），并向 Director 派发 `TrafficIncidentRequest`。**

无头回归 `TrafficPhysicsBridgeTest PASS`：**checks=81 failed=0**，exit 0，两次连续运行输出逐字相同；
20 km/h 正撞壳终速 `-5.2027 m/s`（与 P0 基线 `-5.2440` 差 0.8%、与完全非弹性理论 `-4.9383` 差 5.4%），
动量守恒误差 `0.00%`，锁存后 61 次写命令全部被拒且 `WritesAfterLatch=0`。

T10 覆盖事故车接触摩擦：车道运动学阶段的 friction=0 不能沿用（否则 Jolt 合成摩擦为 0、阻尼也为 0，被撞飞的
AI 车会在地面**无限滑行**）；锁存时换 `OwnedContactFriction=0.75` 后，8 m/s 起滑 **3.90 m** 停住，
停稳后可休眠。修复前同一用例 240 帧仍 8.00 m/s、滑 32 m（即投诉现象）。

T10 同时覆盖事故车**视觉贴地**：壳盒来自 PMC 车体（不含轮子），盒底落在路面上时刚体原点沉到路面下方
一个"轮腔"（`ford_taurus` 实测 0.223 m）。Director 对每辆事故车向下探测地面
（`TrafficPhysicsBridge.TryProbeWreckGround`），渲染池按 `clamp(地面Y − 刚体原点Y, 0, 轮腔)` 把模型连续抬回
轮平面（`TrafficRenderPool.ComputeWreckLift`），所以轮胎不再陷进地面，下落/翻滚过程中也不会跳位。
`BodyEntered` 诊断日志现在每个壳只打印第一条（事故车翻滚时每接触一个新碰撞体都会触发信号，原先会刷屏）。

真实 `bus1.mbd` 审计 `TrafficPhysicsRealMapTest PASS`：**checks=36 failed=0**（task-10 的 30 条 + task-13 的
出生/建筑/壳重叠 6 条），20 壳 1800 tick 巡游误锁存 0、出生穿透 0/20（修前 3/20）、20/20 车道出生位姿与建筑
无重叠；曲率段 40 km/h 追尾由 Jolt 以有限质量接管（壳 8.514 m/s vs 理论 8.602，1.0%）。详见 §6、§7。

---

## 1. API 契约（供 task-6 Director / scene-bridge 调用）

命名空间 `BusDriver.Traffic`。**所有 API 与事件均在主线程调用**（Godot 场景树 / 物理步内）。

### 1.1 数据类型

```csharp
public enum TrafficShellPhase { Kinematic = 0, PhysicsOwned = 1, Recycled = 2 }

public readonly record struct TrafficPoseSnapshot(
    Vector3 Position, Quaternion Rotation, Vector3 LinearVelocity, Vector3 AngularVelocity) {
    public Transform3D ToTransform();
    public static TrafficPoseSnapshot FromTransform(Transform3D transform,
        Vector3 linearVelocity = default, Vector3 angularVelocity = default);
}

public readonly record struct TrafficIncidentRequest(
    int Id, int Generation, string VehicleName, int Frame,
    int ContactCount, Vector3 Impulse,
    Vector3 Position, Vector3 LinearVelocity, Vector3 AngularVelocity);

public readonly record struct TrafficShellState(
    int Id, int Generation, TrafficShellPhase Phase, string VehicleName, float MassKg,
    Vector3 Position, Quaternion Rotation, Vector3 LinearVelocity, Vector3 AngularVelocity,
    int ContactFrames, int LatchFrame, int WritesAfterLatch);
```

- `TrafficPoseSnapshot.Rotation` 用 `Quaternion`（不是 Euler，不是"只给 yaw"）。车道坐标系：
  `Forward=cross(Right, Up)`、`Right=cross(Forward, Up_world)`（AGENTS.md + impl-plan §4）。
- `TrafficIncidentRequest.Position/LinearVelocity/AngularVelocity` 是**锁存帧 Jolt 已解出的物理结果**，
  Director 应用它来初始化事故车辆的动力学状态，不要用车道目标覆盖。

### 1.2 `TrafficPhysicsBridge : Node3D`

| 成员 | 语义 |
| --- | --- |
| `event Action<TrafficIncidentRequest>? ShellLatched` | 壳锁存事件；在桥接节点 `_PhysicsProcess` 派发（同一物理帧 `_IntegrateForces` 之后） |
| `bool DiagnosticInfiniteMass { get; set; }` | **仅测试**：把所有新壳质量替换为 1e6 kg，用于复现"无限质量墙"。默认 `false`，生产禁止打开 |
| `float DiagnosticInfiniteMassKg { get; set; }` | 上者的质量值，默认 `1_000_000` |
| `Node3D? ShellContainer { get; set; }` | 壳挂载父节点；默认自动建 `Shells` 子节点 |
| `TrafficPhysicsShell? SpawnShell(int id, int generation, TrafficModelInfo info, TrafficPoseSnapshot initialPose)` | 创建壳（`initialPose` 为值传递，`AutoSnapSpawnToGround=true` 时可被内部改写）；`id` 已存在或 `info==null` 返回 `null`（必须先 `DespawnShell`） |
| `bool TryApplyPoseCommand(int id, int generation, in TrafficPoseSnapshot pose)` | 逐 tick 下发车道目标；`false` = 被拒（壳不存在 / generation 过期 / 已 PhysicsOwned），调用方必须停止驱动 |
| `bool TryResolveSpawnPose(TrafficModelInfo info, in TrafficPoseSnapshot desired, out TrafficPoseSnapshot resolved, out string reason)` | **出生位姿求解**：5 点向下 raycast 取最高地面、三点拟合路面法线、按盒 8 角最低点 + `SpawnGroundClearanceMeters` 落位，再按 1 cm 步进抬升至形状查询 clear、并额外加 1 cm 求解器余量；纯数学 + 空间查询，不创建/修改刚体 |
| `bool IsSpawnPoseClear(TrafficModelInfo info, in TrafficPoseSnapshot pose, out string reason)` | **出生过滤**：以该车型壳盒做 shape query（mask=`Road\|Terrain\|Vehicle\|Traffic`），判断位姿是否与任何碰撞体相交（含 Terrain 层建筑，`reason` 会分类 `road` / `terrain` / `terrain-layer-static(building-or-prop)` / `vehicle` / `traffic`）；纯查询 |
| `bool TryProbeWreckGround(Vector3 shellOrigin, out float groundY)` | **事故车视觉贴地探测**：从 `shellOrigin + Up*WreckGroundProbeUpMeters(0.8)` 向下 `WreckGroundProbeDownMeters(2.6)` 打 Road\|Terrain 射线；Director 把命中地面交给渲染池抬模型（见 §3.3 第 7 条）。纯查询 |
| `static void ResolveShellBox(TrafficModelInfo info, out Vector3 size, out Vector3 center)` | 壳盒尺寸/中心（与 `SpawnShell` 同一套退化规则）；渲染池算"轮腔"共用 |
| `bool TryExitPhysicsOwned(int id, int generation)` | **恢复机动入口**：把壳从 Jolt 接管切回车道运动学（与 `EnterPhysicsOwned` 对称）；代次必须匹配，成功后同一代次的 `TryApplyPoseCommand` 重新生效；成功 `OwnedExitCount++`（见 `docs/ai-traffic-p4-recovery.md`） |
| `bool IsRecoveryPoseClear(TrafficModelInfo info, in TrafficPoseSnapshot pose, int ownShellId, out string reason)` | **恢复机动 clearance**：壳盒 shape query（抬高 `RecoveryClearanceLiftMeters=0.06 m`、`Exclude` 自身 RID），忽略 Road 层与 `terrain_*` 地面命中，只把建筑/车辆/其它交通壳算阻挡；失败计 `RecoveryPoseUnclearCount` |
| `bool AutoSnapSpawnToGround { get; set; }` | 默认 `false`；为 `true` 时 `SpawnShell` 内部先自动 `TryResolveSpawnPose`（生产建议显式调用，便于拿到 `reason` 与计数） |
| `float SpawnGroundClearanceMeters { get; set; }` | 出生落地余量（米），默认 `0.04` |
| `bool DespawnShell(int id)` | 回收（`QueueFree`）；返回是否找到；**必须在主线程非物理回调中调用**（Director `_PhysicsProcess`/tick 里） |
| `void DespawnAll()` | 回收全部 |
| `TrafficShellPhase? GetPhase(int id)` | `null` = 不存在 |
| `bool IsPhysicsOwned(int id)` | 是否已被 Jolt 接管 |
| `bool TryGetState(int id, out TrafficShellState state)` | 读当前物理状态（渲染池/诊断） |
| `TrafficPhysicsShell? GetShellBody(int id)` | 底层刚体（测试/诊断；Director 不要直接写它） |
| `bool TryDequeueIncident(out TrafficIncidentRequest incident)` | 轮询式消费锁存事件（与 `ShellLatched` 二选一） |
| `IReadOnlyList<int> ShellIds` | 存活壳 ID（升序快照） |
| `static Vector3 BoxInertia(float massKg, Vector3 size)` | 均质盒惯量，壳内部使用 |
| 计数 | `SpawnedShellCount`、`RecycledShellCount`、`ActiveShellCount`、`AcceptedCommandCount`、`RejectedStaleGenerationCount`、`RejectedOwnedCommandCount`、`MissingShellCommandCount`、`IncidentCount`、`PendingIncidentCount`、`LiveRigidBodyCount`、`OwnedExitCount`、`RecoveryPoseUnclearCount`（诊断/断言用） |
| 出生计数 | `SpawnPoseResolvedCount`、`SpawnPoseResolveFailedCount`、`SpawnPenetrationPreventedCount`、`SpawnPoseUnclearCount`、`SpawnSolverLiftMaxMeters`、`SpawnSolverLiftTotalMeters`（诊断/调参用，不影响物理） |

`TrafficPhysicsShell` 暴露给 Director 的只读诊断：`PhysicsOwned`、`ShellId`、`Generation`、`VehicleName`、
`SpawnFrame`、`LatchFrame`、`LatchReason`、`FirstContactCount`、`FirstContactImpulse`、`ContactFrames`、
`LatchPosition`、`LatchLinearVelocity`、`InitialOverlapDetected`、`InitialOverlapDiagnostic`、
`AppliedCommands`、`WritesAfterLatch`（不变量恒 0：锁存后真的写了位姿/速度的次数）、
`OwnedCommandAttempts`（锁存后外部仍尝试下发被拒的次数）、`RejectedCommands`、`Mass`（刚体质量）、`ShellMassKg`、`ShellHalfExtents`、
`BodyEnteredSignals`（收到的 `BodyEntered` 信号数；只用于诊断日志每个壳打印一次，锁存与它无关）、
`PhysOwnedExits`（`ExitPhysicsOwned` 次数）、`OwnedBlockedFrames` / `LastOwnedBlockedFrame`
（接管期间的非地面接触帧数 / 最近一帧；物理帧号，供 Director 判断"最近是否还被挡住"）、
`ExitPhysicsOwned()`（恢复机动前把同一 body 切回运动学：`PhysicsOwned=false`、`CustomIntegrator=true`、
`CanSleep=false`、`friction=0`、速度清零；见 `docs/ai-traffic-p4-recovery.md` §7.1）。

### 1.3 生命周期与调用序列（Director 视角）

```
每辆 AI 车进入"可碰撞范围":
    // 可选但强烈建议（task-13）：出生位姿先落地 + 过滤，避免出生穿透/建筑重叠
    bridge.TryResolveSpawnPose(info, desiredPose, out resolvedPose, out why)   // _Process 里调用即可
    bridge.IsSpawnPoseClear(info, resolvedPose, out why)                       // false → 跳过本 tick，下 tick 换位姿重试
    bridge.SpawnShell(id, generation, assetInfo, resolvedPose)                 // 未接管前无任何物理模拟
每物理 tick（未接管）:
    bridge.TryApplyPoseCommand(id, generation, pose)                  // 覆盖式下发，不是累加
碰撞 → 桥接事件:
    bridge.ShellLatched += incident => director.AcceptIncident(incident)  // Id/Generation/物理速度
接管后:
    bridge.TryApplyPoseCommand(...) 恒返回 false（命令被拒是契约，不是错误）
Director 决定移除/重生:
    bridge.DespawnShell(id);  generation++;  bridge.SpawnShell(id, generation, ...)
```

要点：

- **generation 是唯一防旧命令机制**：重生必须 `Despawn` → `generation+1` → `Spawn`，否则旧 AI 实体的
  车道命令会驱动新壳（P0 场景 F 已验证旧 epoch 命令 100% 被拒）。
- 桥接每 tick 覆盖式写目标，`TryApplyPoseCommand` 返回 `true` 只表示"本帧已接受"，不代表壳已到目标。
- 锁存后**不要**再写壳的速度/位姿/Transform；需要移动事故车请走它自己的动力学/拖车逻辑。
- 桥接不依赖 `TrafficDirector` 类型，只用委托/record，可独立单测（本任务就是这么做）。

### 1.4 场景集成（scene-bridge / Map）

- 桥接节点挂到 map root 下（`new TrafficPhysicsBridge{Name="TrafficPhysics"}`），壳默认落在 `Shells` 子节点。
- 壳 `CollisionLayer = WorldPhysicsLayers.Traffic (16)`，`CollisionMask = Road|Terrain|Traffic|Vehicle`。
  玩家默认 mask 不含 `Traffic`，要撞 AI 车需玩家侧 `CollisionMask |= Traffic`（P0 报告已列为唯一协调点，
  本任务不改 `src/vehicle/**`）。
- 无头测试返回码用 `GetTree().Quit(code)`，不要 `System.Environment.Exit`（见 p4-bridge §3）。

---

## 2. P0 约束对照表

| P0 约束（`docs/ai-traffic-p0-collision.md` §2/§4） | 生产实现 | 证据 |
| --- | --- | --- |
| 接管判定只能在 `_IntegrateForces` 入口读接触，立刻锁存 | `TrafficPhysicsShell._IntegrateForces`：`GetContactCount()/GetContactImpulse()` 求和 → `EnterPhysicsOwned` → 本帧 `return` | 测试 T2 锁存帧速度 = 理论值，`WritesAfterLatch==0` |
| 禁止 `_PhysicsProcess` 写目标 + 仅 `body_entered` 锁存 | `_PhysicsProcess` 只计 `ContactFrames`；`body_entered` 只打印诊断 | 代码结构 + T2 |
| 锁存后不覆盖速度/位姿、不重复施加冲量 | `PhysicsOwned` 后 IF 直接 return；`ApplyPoseCommand` 拒绝并计 `OwnedCommandAttempts`（真正写入计数 `WritesAfterLatch` 恒 0） | T3 锁存后 100 次命令全拒且位姿/速度不变 |
| 同一 body/shape 切换，不重建不二次接管 | 只改 `CustomIntegrator=false`、`GravityScale=1`，无 `QueueFree`/`AddChild` | T3 `GetInstanceId()` 不变、shape 不变 |
| 锁存后恢复重力、不再悬空 | `GravityScale=1`（原为 1 但被 custom integrator 屏蔽） | T4 锁存后 y 单调下降并落地 |
| 旧 generation 命令无效 | `TryApplyPoseCommand` 先比 generation | T5 旧代次命令全拒 |
| 初始重叠必须显式诊断 | 出生 ≤2 物理帧内接触 → `InitialOverlapDiagnostic` + `GD.PrintErr` | T6 |
| 有限质量（非无限质量墙） | 壳质量来自 `TrafficModelInfo.CollisionShellMassKg`，惯量 `BoxInertia` | T2 动量/收敛速度 vs 理论；T7 无限质量对照可被检测 |
| 回收无泄漏 | `DespawnShell` → `QueueFree` + 字典/ID 列表移除 | T8 节点数归零 |
| 两次连续锁存/重建安全 | 每 body 独立状态，重建新 generation | T9 |

## 3. 测试（`scenes/dev/TrafficPhysicsBridgeTest.tscn`，headless）

### 3.1 复现命令

```bash
cd /d/Code/Godot/bus-driver
dotnet build "Bus Driver.csproj"                        # 0 error 硬门槛
"D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe" \
  --path . --headless --fixed-fps 60 scenes/dev/TrafficPhysicsBridgeTest.tscn
# 末行：TrafficPhysicsBridgeTest PASS / FAIL；退出码 0/1（GetTree().Quit）
```

结果：**checks=81 failed=0，exit 0**；连续两次运行 `[TrafficPhysicsTest]` 输出逐字相同（固定 fps/位姿/无随机项）；
全程无 `ERROR:`/`SCRIPT ERROR:`，退出时无 `ObjectDB instances leaked`（对比 P0 场景的泄漏噪音）。

### 3.2 实测结果（关键数值）

车型 `ford_taurus`：mass=1500 kg，壳 1.84×1.22×4.98 m，壳中心 (0, 0.83, 0)，惯量 (3305, 3540, 615) kg·m²。

| 用例 | 断言 | 实测值 |
| --- | --- | --- |
| T1 运动学跟随 | 位姿误差 <1e-2；无接管；无车辆动力学子节点；IF 阶段 `CustomIntegrator=true` | `max|pos-target|=0.00000 m` / 60 帧，phase=Kinematic，children=1（仅 BoxShape3D），`custom_integrator=True`，末速 8.000 m/s |
| T2 20 km/h 正撞 | 首次接触冲量非零；锁存；事件只派发一次；有限质量收敛速度；动量守恒；锁存后写全拒 | latchFrame=102，contacts=4，`|impulse|=7399.9 N·s`；壳 vz `0→-5.2027`（理论 -4.9383，5.4%；P0 基线 -5.2440，0.8%），玩家 vz `-5.5556→-4.9052`；`p=-66666.7` 前后一致（err 0.00%）；锁存后 61 次命令 accepted=0、`writesAfterLatch=0`、`ownedAttempts=61` |
| T2 事件时序 | `ShellLatched` 在该帧 `_PhysicsProcess` 派发；载荷=锁存帧物理状态 | `dispatchFrame=102 == incidentFrame=102 == latchFrame=102`；`dv=0.00000`（incident 速度 = 壳锁存速度） |
| T3 锁存后拒写 | 100 次 hijack 全拒；位姿/速度/角速度不变；同一 instance/shape；`custom_integrator=false` | accepted=0/rejected=100；`|dpos|=0.00005 m`、`|dvel|=0.0000 m/s`、`|drot|=0.00000 rad`（命令要求 +50..149 m / 30 m/s / 2 rad·s⁻¹）；instanceId 不变、shape=(1.8431439, 1.216881, 4.979425) 与资产一致 |
| T4 重力恢复 | 空中锁存后 150 帧内下落并落地（不悬空） | air-latch f=283 y=7.17 → y=-0.24（drop 7.41 m），box 底 y=-0.020 m，vy≈0，contacts=153，`custom_integrator=False` |
| T5 旧代次 | 旧 generation 命令被拒；重建后新代次可驱动 | gen1 接受、gen2 命令拒（`rejectedStale=1`）；回收重建 id=5 gen=2：旧代次再拒、新代次接受（spawns=2/recycles=1） |
| T6 初始重叠 | 出生接触即诊断且仍接管 | `INITIAL_OVERLAP @f=440 (spawn f=439): contacts=4 impulse=0.0 …` + `GD.PrintErr`，phase=PhysicsOwned，incidents=1 |
| T7 无限质量对照（非合格路线） | 检测器必须识别"玩家被无限质量墙挡回" | 壳 `|dv|=0.0043`、玩家 `|dv|=5.8745`（20 km/h 入射被几乎原速反号，vz→+0.3189）→ detector fired=True；对照 T2 正常有限质量：壳 `|dv|=5.20`、玩家 `|dv|=0.65` |
| T8 回收 | 5 壳在位姿；回收后节点/容器归零；ID 失效 | 5 壳位置 `max|pos-commanded|=0.00000 m`（x=[0,6,12,18,24]）；一个壳先接管再统一回收；`rigidBodiesAfter=0 containerChildrenAfter=0 active=0 recycled=5 liveRigidBodyCount=0`，`GetPhase(80)=null` |
| T9 连续两次锁存/重建 | 两次锁存均派发；重建后旧壳不共存、旧代次被拒 | 第一次 latch f=555（dispatch 555）；Despawn 后 `liveRigidBodyCount=0`、`GetShell(9)=null`；重建 gen2 后 `liveRigidBodyCount=1`、`oldShellValid=False`、`getShellBodyIsGen2=True`；第二次 latch f=562，`generations=[1,2]`、`dispatchFrames=[555,562]` |
| T10 锁存后残骸被路面刹住（投诉回归） | 运动学阶段 friction=0；锁存后 friction>0.5、`CanSleep`；8 m/s 起滑后减速并停住，滑行距离有界；锁存后不再写入 | 锁存时 friction `0.000→0.750`、`canSleep=true`；锁存瞬间水平速度 8.00 m/s，90 帧后 0.00 m/s、240 帧后 0.00 m/s，XZ 滑行 **3.90 m**（合成 μ≈sqrt(0.75×1.0)=0.87，理论 8²/(2µg)=3.75 m）；`writesAfterLatch=0`。修复前同一用例：friction 0.000、240 帧仍 8.00 m/s、滑行 32.00 m（无限滑行） |
| T10 残骸视觉贴地（投诉回归） | 向下探测命中地面；刚体原点确实沉到路面下方（=轮腔）；渲染模型抬回轮平面；抬升量≈轮腔 | `probeHit=True groundY=0.000`；壳原点 `y=-0.223`、cavity=0.223；`visualY=-0.000`（修复前 = 刚体原点 -0.223，轮胎陷地）；`lift=0.223` |
| T11 退出物理接管（恢复行驶入口） | `TryExitPhysicsOwned` 后壳回运动学、位姿命令重新生效、渲染能切回车道控制；错代次/二次退出被拒 | 锁存期间命令被拒（`ownedCommandAttempts=1`）；错代次退出被拒；exit 后 `owned=False phase=Kinematic`、friction `0.750→0.000`、`customIntegrator=True canSleep=False`、`OwnedExitCount/PhysOwnedExits=1`；二次退出被拒；退出后同代次命令生效（`z=6.000`）；`ownedBlockedFrames=1 lastOwnedBlockedFrame=814 latchFrame=813`；渲染 `ResumeLaneControl(0.2 s)` 收敛 `visual z=10.0` |
| 收尾 | 场景结束无遗留刚体 | `RigidBody3D descendants at end = 0` |

### 3.3 本轮新确认的引擎行为（写实现时要记住）

1. **`CustomIntegrator=true` 时 `_IntegrateForces` 里写的 `state.Transform` 就是该物理步的最终位姿**，
   默认力积分不会再加 `v·dt`。T1 第一版把期望写成 `targetPos + v·Dt`，得到恒定 `0.13333 m`
   （`8 m/s × 1/60 s`）偏差；改成 `targetPos` 后误差归零。→ 车道运动学目标位姿必须写成"本步结束时应处的位置"。
2. **接触回调与 `_PhysicsProcess` 的次序**（P0.0 已测，本场景再次验证）：同一帧内 `_IntegrateForces`
   先于 `_PhysicsProcess`；`ShellLatched` 由桥接在 `_PhysicsProcess` 派发时，派发帧号 == 锁存帧号
   （T2/T9 断言 `dispatchFrame == incidentFrame == latchFrame`）。测试里 `await physics_frame` 在帧起始恢复，
   因此看到"已锁存"后要再等 1 帧才能看到事件（T9 第一版 `incidents=0` 就是这个原因）。
3. **`Node3D.GlobalPosition/GlobalBasis` 在未入树时会被忽略**并打印
   `ERROR: Condition "!is_inside_tree()" is true. Returning: Transform3D()`。壳必须先 `AddChild` 再 `Configure`
   （T8 第一版五个壳全堆在原点互相 `body_entered`，就是这个 bug；现已由 T8 `five-shells-at-commanded-poses` 盯住）。
4. **地面接触过滤**：运动学阶段壳贴地出生必然与 road 层接触，若不区分会在出生当帧误锁存
   （P0 原型靠悬空 0.2 m 规避，生产不能靠它）。实现用 `IsGroundOnlyContact`：接触体层仅含
   road|terrain 时不算接管触发；锁存之后不再过滤（地面碰撞恢复）。
5. `Node3D` 子节点顺序无关；**测试场景的**地面用 `PhysicsMaterial Friction=0/Bounce=0` 保证纯法向冲量、便于末期速度对理论值。
   **生产壳锁存后必须换回接触摩擦**（见下一条），两者不要混为一谈。
6. **车道运动学阶段的 friction=0 不能在动力学阶段沿用**：锁存只关 `CustomIntegrator` 还不够。同一材质保持
   friction=0 时，Jolt 合成摩擦 `sqrt(0×路面1.0)=0`，而壳的 `Linear/AngularDamp=0`、`CanSleep=false`，被撞飞的
   事故车会以初速**无限滑行**（T10 修复前：8 m/s 经 240 帧仍 8.00 m/s、滑 32 m；玩家看到的就是"撞完之后车在地面自由滑动"）。
   锁存时把同一 body 的材质换成 `TrafficPhysicsBridge.OwnedContactFriction=0.75` 并置 `CanSleep=true`：
   合成 μ≈0.87，8 m/s 滑 3.90 m 停住；停稳后允许休眠，残骸不会永久唤醒耗物理步（残骸保留到事故回收距离）。
7. **壳盒（PMC 车体碰撞）不含轮子，刚体原点 ≠ 模型原点**：壳盒底比模型原点（轮平面）高一个"轮腔"
   （`CollisionShellCenter.Y − CollisionShellHalfExtents.Y`，19 款车实测 0.16–0.45 m，`ford_taurus` 0.223）。
   运动学阶段位姿来自车道（原点=轮平面），看不出问题；锁存后盒底落到路面，刚体原点沉到路面下方一个轮腔，
   若渲染直接按刚体原点摆模型，玩家看到的就是**轮胎/车体陷进地面**。修复在渲染侧（物理零改动）：
   Director 每 tick 对事故车向下探测 Road|Terrain（`TryProbeWreckGround`，起点刚体原点上方 0.8 m、下探 2.6 m），
   渲染池把模型沿世界 +Y 抬 `clamp(地面Y − 刚体原点Y, 0, 轮腔)`。抬升量随下落连续变化，所以锁存瞬间不跳位；
   翻车（原点高于地面）时 clamp 到 0，不做任何抬升。
8. **`ExitPhysicsOwned` 是接管契约的对称出口（恢复行驶入口）**：`TryApplyPoseCommand` 在 `PhysicsOwned` 时
   永远返回 false，所以"把残骸开回车道"之前必须先把同一 body/shape/mass 切回运动学
   （`CustomIntegrator=true`、`CanSleep=false`、接触摩擦回 0、速度清零）。退出后**旧 generation 仍有效**，
   同代次位姿命令立即重新生效；但同一代次的第二次退出必须被拒（防重复调用/误重连）。
   Director 在规划成功、下发机动前退出，`CompleteRecovery` 里再做幂等兜底；机动全程还是原来的壳，
   所以 rejoin 后不需要重建刚体，视觉上就是这辆车自己开回车道（详见 `docs/ai-traffic-p4-recovery.md`）。

### 3.4 与 P0 基线差异的解释

- 20 km/h 正撞壳终速 `-5.2027` vs P0 `-5.2440`（0.8%）：生产壳质量/形状来自资产库（1.84×1.22×4.98、惯量 3305/3540/615），
  P0 用的是通用盒 2.0×1.6×4.5（质量同为 1500）——差异来自形状/接触点高度，不是接管路线问题。
- 与完全非弹性理论 `-4.9383` 的 5.4% 偏差主要来自 Jolt 的穿透恢复：末期 `|v_shell - v_player| = 0.298 m/s`
  的残余分离速度。验收按"对 P0 基线 <5%"判定通过；若未来要求更贴近理论值，可在桥接里对事故车做
  restitution/接触阻尼标定（属 Director 调参，不影响物理正确性）。

## 4. 已知缺口 / 未做

1. **多 shape / LOD 壳**：每车只用资产库的主凸盒（`CollisionShellSize`），不做多盒复合、不做高/低模切换壳。
2. **低速/静止接触不接管**（有意）：`IsGroundOnlyContact` 只过滤"纯 road/terrain"接触。若 AI 车与另一辆
   **静止 AI 壳**贴住，会在接触帧接管——设计上合理（两车接触就是事故），但会在车队排队时产生大量事件，
   Director 侧需要按 `ImpactSpeed` 阈值过滤（本桥接只报事件，不做阈值判断）。
3. **玩家碰撞层**：玩家 `VehicleController.CollisionMask` 当时 = Road|Terrain|Trigger，不含 `Traffic(16)`，
   所以真实玩家车撞不到 AI 壳（本场景用独立测试玩家刚体，mask=Road|Traffic）。**这是唯一需要
   `src/vehicle/**` 改动的协调点**，P0 报告已列；本任务按约束未改。
   *（task-7 验收时 lead 已在 `VehicleController.cs:170-176` 追加 `WorldPhysicsLayers.Traffic` 并复跑
   `VehicleDynamicsTest` 8/8 + 系统回归，此处保留原始记录。）*
4. **接管后不由桥接模拟车辆动力学**：`CustomIntegrator=false` 后壳就是普通 Jolt 刚体（重力 + 摩擦 + 接触，
   摩擦来自锁存时换上的 `OwnedContactFriction`、见 §3.3 第 6 条），不做轮胎/悬架/发动机。事故车的"整车动力学"
   由 Director/AI 事故状态机决定（P0 §4 要求：由上层接管，桥接只交物理状态）。
5. **回收时机**：`DespawnShell` 用 `QueueFree`，节点在本帧末释放；同帧重新 `SpawnShell` 同 id 是允许的
   （T5/T9 验证），但**同一帧**先 despawn 再 spawn 再查询 `LiveRigidBodyCount` 会看到 1（旧节点还没释放完）。
6. **事件派发线程/顺序**：`ShellLatched` 在桥接 `_PhysicsProcess` 内同步派发；若 Director 的 `_PhysicsProcess`
   排序在桥接之前，Director 会在**下一帧**才看到事件。scene-bridge 需保证桥接节点先于 Director 处理
   （或 Director 直接消费 `TryDequeueIncident` 队列，队列是同步入队的）。
7. **`OwnedCommandAttempts` vs 桥接计数**：桥接拒绝（`RejectedOwnedCommandCount`）和壳内拒绝（`OwnedCommandAttempts`）
   都计数；`TryApplyPoseCommand` 走桥接路径时壳内计数也会 +1（两次计数同一次尝试），排查时不要相加。
8. **性能**：每壳一个 `RigidBody3D`+`BoxShape3D`；未做远超视距的分帧创建（Director/Map 负责节流）。
   本场景 5 壳 + 81 断言约 4 s（含 2 s 引擎启动；T10 再加约 300 个物理帧，锁存后 240 帧观察残骸）。
9. **出生位姿求解只覆盖单盒壳**（task-13）：`TryResolveSpawnPose`/`IsSpawnPoseClear` 只查 `CollisionShellSize`
   的单 BoxShape；多盒/LOD 碰撞体需扩展。只防"出生即重叠"，不防"路线把运动学壳开进建筑"（见 §7.2/§7.5）。
10. **事故车视觉贴地只做竖直探测**（投诉回归）：抬升量取自壳原点正下方一条 Road|Terrain 射线，沿世界 +Y 抬
    `clamp(地面Y − 刚体原点Y, 0, 轮腔)`。不做地形法线对齐、不查"残骸压在另一辆事故车/道具上"（Traffic/Vehicle
    层不在掩码里，射线会穿过它们打到下方路面，lift 自然为 0），坡面/台阶边缘的贴地误差上限约一个轮腔；
    翻车时按 clamp 不抬升。

## 5. 与 §1 契约的偏差（向 lead 汇报项）

- 新增 `TrafficPhysicsShell`（`src/traffic/TrafficPhysicsShell.cs`）= 壳子类，独立文件（AGENTS.md：一个 partial
  Godot 类一个文件）。在 lead 写域清单之外，但与 `TrafficDirector`/`TrafficRenderPool`/Map 无交集。
- `TrafficPoseSnapshot`/`TrafficIncidentRequest` 与 core 的 `PoseSnapshot`/`IncidentRequest` **语义不同、不合并**：
  前者是世界空间刚体载荷（位置+四元数+线速度+角速度 / 冲量+接触数+锁存帧物理状态），后者是车道空间发布位姿与
  极简事故请求（`{TrafficId Id, float ImpactSpeed}`）。Director 负责转换：车道 `PoseSnapshot` → `TrafficPoseSnapshot`；
  `TrafficIncidentRequest` → core `IncidentRequest{ Id, ImpactSpeed = |v_player - v_shell| }`。
- 契约其余部分（类型名/方法签名/事件名/派发时机）与 §1 一致，无破坏性改动。

## 6. 真实烘焙图物理审计（`scenes/dev/TrafficPhysicsRealMapTest.tscn`，task-10）

§3 的 T1–T9 全部跑在合成直道上（平面、无地形、无曲率）。本节把同一套桥接放到 **真实 `bus1.mbd`** 上：
真实 lane graph + 真实道路/地形 chunk 碰撞几何，验证运动学阶段的"纯 road/terrain 接触过滤"在曲率、坡度、
路缘、地形条带、流式重载下不会误锁存。

### 6.1 复现

```bash
dotnet build "Bus Driver.csproj"
"D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe" \
  --path . --headless --fixed-fps 60 scenes/dev/TrafficPhysicsRealMapTest.tscn
# 输出 TrafficPhysicsRealMapTest PASS/FAIL，exit 0/1（GetTree().Quit，不用 Environment.Exit）
# 可选：BUSDRIVER_REALMAP_PROGRESS=<path> 把每行日志即时追加到文件
```

无头 + `--fixed-fps 60` 下整场约 **2 s**（1800+ 物理步按最快速度跑完；不是实时 30 s）。
连续两次运行除"耗时毫秒数"外逐行相同（graph build 149/128 ms、chunk 213/175 ms、ground 16/17 ms、
asset 62/55 ms 是唯一差异），物理数值完全一致。

### 6.2 真实图装载（R0）

| 项 | 数值 |
|----|------|
| 地图 | `/map/bus1.mbd`（VFS 挂载，`GameBootstrap` 自动挂 base） |
| lane graph | 5779 lanes / 317362 samples，build 128–172 ms，version 229784018 |
| 种子车道 | `lane#4705` len 88.1 m width 4.50 curv 0.0395 limit 13.9 m/s origin 6619 |
| chunk 流 | ChunkSize 256 / LoadRadius 320 / UnloadRadius 640，只生成 road+terrain；全图 485 chunks / 7615 origins，聚焦区块在 **175–313 ms** 内就绪（waitFrames=0），实际加载 4 chunk / 23 origins |
| 落在已加载区的候选车道 | 47 条（要求 ≥24；每条 start/mid/end 及中间采样都在已加载 chunk 内） |
| lane 高度 vs 真实碰撞面 | 8/8 条向下 raycast（mask=VehicleGroundMask）命中 `road_mesh_col`，delta ∈ [−0.006, +0.004] m → lane graph 的 Y 可直接用于壳落位 |
| 资产库 | 19 款车全部有碰撞壳（ambulance、buick_century、…） |

### 6.3 R1–R6 结果（task-10：`checks=30 failed=0`；task-13 追加 R7 出生/建筑断言后 `checks=35 failed=0`，见 §7）

| 场景 | 断言与实测 |
|------|-----------|
| **R1** 20 壳沿真实车道巡游 1800 物理步（30 s 仿真，6 m/s，49 次换道） | `max|pos−commanded| = 0.00012 m`（阈值 0.01）；**锁存 0/20、incident 0**；被过滤的地面接触 **34819 contact-frames**（证明过滤确实在真实几何上生效，否则该断言是空验证）；20 壳全部存活且仍 `Kinematic` |
| **R2** 2 壳横向偏移 ±(Width/2+0.3)=±2.55 m 沿路缘 300 步（laneWidth 4.50） | 接触 **600 contact-frames**，**0 锁存**，`max|dy−commanded| = 0.0067 m` |
| **R3** 最曲车道（`#4709` len 45.8 curv 0.0559）40 km/h 追尾（12000 kg 测试玩家 → 3500 kg ambulance 壳） | **锁存 tick 40**，锁存理由 `if_contact(contacts=1, impulse=5601.0 N·s)`（只统计非地面接触；同帧 8 个接触里 7 个是地面接触被过滤，`firstAnyContact=8/0.0 N·s` 只是停放接触）；壳终速 **8.514 m/s** vs 完全非弹性理论 **8.602 m/s**（err **1.0%**）、vs P0 追尾基线按速度/质量缩放 **10.461**（err 18.6%，阈值 25%）；速度方向与车道前向 `dot=0.9998`；玩家撞后 8.629 m/s。冲量 5601 N·s ≠ 0 → 是 Jolt 解出的真实冲量，不是我们写速度 |
| **R4** 同一车只锁一次 + 锁存后命令全拒 | 锁存 tick 15；`ShellLatched` 事件 **1（锁存时）/ 1（再 300 步后）**；300 条命令 **accepted=0 rejected=300**（命令要求 0…29.9 m 位移、30 m/s、2 rad/s）；`|endPos−latchPos| = 2.645 m`（6 m/s 锤击+重力的真实位移；若命令生效应偏移 30.0 m）；`custom_integrator=false gravity=1` |
| **R5** 沿真实车道 200 轮 spawn/despawn | spawns=224 recycles=224；末态 `liveRigidBodies=0 activeShells=0 containerChildren=0 场景 RigidBody3D=0`；generation 单调（lastGen=200）；旧句柄 `IsInstanceValid=false`；旧代次命令被拒（`bridgeRejectedStale=199`） |
| **R6** 壳瞬移 +500 m（模拟流式重载）逐帧命令 120 步 | 不锁存（`phase=Kinematic`，`initialOverlap=False`，仅 3 contact-frames 地面接触）；`max|pos−teleportTarget| = 0.00000 m`（阈值 0.01）；位置/线速度/角速度全程有限 |
| 收尾 | 场景内 `RigidBody3D` 归零 |

### 6.4 真实几何上发现的问题（含本轮修的 2 个壳 bug）

1. **过滤在真实几何上成立**：曲率段、路缘/路肩、地形条带、坡度都没有误锁存（R1/R2 共约 35400 个
   被过滤的地面接触帧、0 锁存），40 km/h 真实曲率追尾仍由 Jolt 以有限质量接管（R3 1.0% 误差）。
2. **出生穿透（真实风险，未阻塞门禁）**：20 个壳里有 **3 个**在出生第一个物理步被判 `INITIAL_OVERLAP`
   （`gmc_10ft` 362.2 N·s、`ford_transit1` 92.2 N·s、`chevrolet_venture` 113.1 N·s，均 `nonGroundContacts=0`）。
   原因：我们把壳的盒底贴到**车道起点单点** raycast 到的地面高度，但车壳沿车道延伸 4.5–9 m，在曲率/坡度段
   另一端的真实路面更高 → 车壳一角埋进路面，Jolt 用穿透修正推出来。
   影响：不误锁存（地面接触被过滤）、R1 跟随误差仍 1.2e-4 m（我们每 tick 重写目标位姿），但会浪费穿透修正冲量。
   **生产建议**：出生时给 +3~5 cm 离地间隙，或沿壳 footprint 在前后/中心做 3 点地面探测取最高值，并按 lane `Up`
   对齐俯仰（本测试已用 graph `Up` 旋转，单点高度仍是误差源）。
   **→ task-13 已实现并修复：修后 0/20 出生穿透（详见 §7.1）。**
3. **修的 bug A（诊断误报）**：`TrafficPhysicsShell.DetectInitialOverlap` 原判据是"出生后 2 帧内任何接触"，
   真实图上每个贴地出生的壳都会命中 → 首次运行刷了 **225 行** `INITIAL_OVERLAP` 错误日志。
   现判据：只有"存在非地面层接触"或"地面接触冲量 ≥ 75 N·s（超过停放级别）"才算初始重叠。
   P4 T6（人为重叠，`nonGroundContacts=4`）仍然正确报警 → 回归 55/55 PASS。
4. **修的 bug B（接触帧重复计数）**：`ContactFrames` 同时在 `_PhysicsProcess` 和 `_IntegrateForces` 里累加，
   一个物理步计两次（R1 34819 是修正后的数字，之前是 69618）。现只由 `_IntegrateForces` 计数。
5. **建筑碰撞在 Terrain 层**（`BuildingSpawner.cs:846` 用 `WorldPhysicsLayers.Terrain` 建建筑碰撞体）：
   本测试 `SpawnBuildings=false` 没加载建筑，所以**这条路径未验证**。若 AI 壳出生/行驶在被建筑碰撞占住的
   位置，会被 `IsGroundOnlyContact` 当"地面"而**不锁存**（只做穿透修正）。要么给建筑单独物理层，要么
   Director 保证车道不会与建筑碰撞体重叠。
   **→ task-13 用 `IsSpawnPoseClear` 盒形查询在出生前兜底，真实图上 20/20 车道出生位姿与建筑无重叠（详见 §7.2）。**
6. **壳-壳重叠会互相锁存**：运动学阶段只过滤 `Road|Terrain`，两个**都在运动学阶段**的 AI 壳若被命令到
   同一位置（换道/路口/排队），会以 `Traffic(16)` 层接触 → 双双锁存成动力学。本测试用"不同车道 + 换道
   去重"避免了此情形。P4 Director 必须保证运动学壳互不重叠，或由设计决定是否把 `Traffic` 层也纳入运动学
   过滤（`TrafficPhysicsBridge.KinematicGroundContactLayers` 是单点开关，改它要重新评估"两车接触=事故"语义）。
   **→ task-13 决定保持 `Traffic` 不纳入过滤（两车接触=事故语义），约束与检测手段见 §7.3。**

### 6.5 残留风险

- **陡坡/超高弯**：R1 用 6 m/s 巡游、R3 用 40 km/h，未覆盖高速过弯、陡坡起停、跳跃/腾空；出生穿透在更陡
  坡度上会更严重（见 6.4-2）。
- **流式卸载**：R6 只用"瞬移 500 m"模拟重载，没有真正让 chunk 在壳下方卸载再加载；`AcquirePhysicsRegion`
  租约（防止事故车/近场壳掉进真空）本测试未接，属 Director/Map 集成要验证的路径。
- **接管时刻的 chunk 边缘**：壳锁存后变成普通刚体；若其所在 chunk 被流式卸载，会掉出世界。需要 Map 侧对
  "有 PhysicsOwned 壳的 chunk"持有租约（P4 §4 已列缺口）。
- **多壳同时碰撞**：R3/R4 是单车撞击；多壳连环碰撞（尤其锁存后壳撞到另一运动学壳）没有数值基线。
- **退出噪音**：场景结束时 Godot 打印 `57 ObjectDB instances were leaked at exit / 4 resources still in use`
  （chunk manager 的 chunk 节点在 `Quit` 后才释放）；exit code 不受影响，但说明结束路径没有显式释放
  chunk 资源——只在测试场景出现，生产 `WorldChunkManager` 生命周期由 Map 管。
- **性能**：本测试跳过 prefab/model/building/mover/sign 只生成 road+terrain；全量生成下 chunk 就绪时间和
  内存都会显著上升，本审计不能替代 `MapDriveTest` 级性能验证。

### 6.6 本轮文件

- 新增 `src/traffic/dev/P4/Physics/TrafficPhysicsRealMapTestScene.cs`（task-10 交付 R0–R6 + 30 断言；
  task-13 追加 R1 出生断言与 R7 后为 R0–R7 + 36 断言，见 §7）
- 新增 `scenes/dev/TrafficPhysicsRealMapTest.tscn`
- 修改 `src/traffic/TrafficPhysicsShell.cs`（仅诊断/计数修正：6.4-3 初始重叠判据、6.4-4 接触帧重复计数；
  不涉及锁存路径、不改变 §1 契约，P4 回归仍 55/55 PASS）
- 本文档 §6（本节）

---

## 7. task-13：出生贴地 / 建筑重叠过滤 / Director API 约定

本节把 §6.4 第 2、5、6 条（未阻塞门禁但真实存在的风险）做成实现 + 数字 + 契约。

### 7.1 A：出生穿透 3/20 → 0/20

**实现**（`TrafficPhysicsBridge.TryResolveSpawnPose`，纯数学 + `PhysicsDirectSpaceState3D` 查询，不创建/修改刚体）：

1. 在期望位姿的壳盒中心 + 前后（±0.8·半长）+ 左右（±0.8·半宽）共 **5 点**向下 raycast（mask=`Road|Terrain`），取最高命中点 `groundPeak`；
2. 前/后/右三点拟合路面法线（`(front−rear)×(right−rear)`，`Y<0` 翻转，`Y>0.5` 且有限才采用，否则退回世界 Up）；
3. 以该法线构造 `Basis(planeRight, normal, planeForward)`（`planeForward` = 前向投影到路面），把壳盒 **8 个角**的最低点对齐到 `groundPeak + SpawnGroundClearanceMeters(0.04 m)`；
4. 用壳盒 shape query 逐步抬升（1 cm/步，最多 20 步）直到 query clear，再额外加 **1 cm 求解器余量**（`SpawnSolverPaddingMeters`）——查询用的是精确几何，Jolt 求解器还会叠 margin，实测仅 4 cm 余量时 `gmc_10ft`（9 m 级长壳）出生首帧仍擦出 **102.3 N·s** 接触冲量，加 1 cm 后归零。

**修前/修后（同一张 `bus1.mbd`、同一 20 条候选车道、1200 kg–8000 kg 车壳、固定 fps/位姿）**：

| 指标 | 修前（单点 groundY） | 修后（`TryResolveSpawnPose`） |
|------|---------------------|------------------------------|
| 期望位姿被 shape query 判定相交 | **13 / 20** | 0 / 20（落地位姿全部 clear） |
| 出生首 2 帧 `INITIAL_OVERLAP` 壳数 | **3 / 20**（gmc_10ft 362.2 N·s、ford_transit1 92.2、chevrolet_venture 113.1） | **0 / 20**（`maxGroundContactImpulse=0.0 N·s`） |
| 求解器余量抬升 | — | `solverLiftMax=0.010 m`、`avg=0.010 m`（仅固定 padding；20 个位姿本身在 +4 cm 后都已 clear） |
| R1 巡游跟随误差 / 误锁存 | 0.00012 m / 0 | 0.00012 m / 0（不受影响） |

长壳样例（`fire_dep`，`bodySize.Z=9.16 m`，lane#2127）：
`snapped y 52.026→52.163 m (groundPeak=52.472, clearance=0.04 m, solverLift=0.01 m, probes=5/5, normal=(-0.03,1.00,0.02), desiredClear=True, resolvedClear=True)`。

**不放松既有告警**：P4 T6（人为把壳放进另一碰撞体，`nonGroundContacts=4`）仍报 `INITIAL_OVERLAP` →
`TrafficPhysicsBridgeTest` 保持 **55/55 PASS**。

### 7.2 B：建筑碰撞（Terrain 层）与出生过滤

`BuildingSpawner.cs:846` 把建筑碰撞体放在 `WorldPhysicsLayers.Terrain`（与路侧地形同层），所以**不能靠层**区分
"贴地"与"撞建筑"。task-13 用盒形 shape query 做出生前兜底，并新增 R7 用例在真实图上量化：

- R7 做法：释放 phase-1 chunk，另建 `MapRootBuildings` + 第二个 `WorldChunkManager{SpawnBuildings=true}` 重新加载同一区域
  （2 帧就绪，4/485 chunks，**30 个建筑碰撞体**——Terrain 层且名字以 `_col` 结尾）。
- **20/20 个车道出生位姿在 `TryResolveSpawnPose` 之后与建筑/任意碰撞体均无相交**：
  `R7 lane-spawn-poses-clear: PASS | scanned=20 unclear=0 buildingOverlaps=0 resolveFailures=0`。
- **检测器非空验证**：把壳盒放到建筑碰撞体 AABB 中心 → 判为 unclear，reason 分类正确：
  `layer=2 terrain-layer-static(building-or-prop) name=building_mesh_col`。
  即 `IsSpawnPoseClear` 的 reason 会告诉 Director 该位姿是被建筑占住的（可分类上报/跳过），而不是静默放行。

**可落地的 Director 规则**（已与 scene-bridge 对齐，签名与参数名不改）：

```
每 tick 候选生成：
  TryResolveSpawnPose(info, desired, out resolved, out why)   // 失败 → 跳过，下一 tick 换位姿重试
  IsSpawnPoseClear(info, resolved, out why)                   // false → 跳过；why 含 building-or-prop/traffic 分类
  SpawnShell(id, generation, info, resolved)
```
两个 API 只做空间查询 + 纯数学：可在 `_Process`（不在 `_PhysicalProcess`）调用，同一 tick 对多个候选位姿安全重复调用，
不创建/修改刚体或桥接状态。`AutoSnapSpawnToGround` 保持默认 `false`（生产显式调用以便拿到 reason/计数）。

**限制（务必知道）**：
1. 查询只覆盖壳盒（单 BoxShape）；将来多形状/LOD 碰撞体不在查询范围。
2. 查询只能看**已加载**的 chunk；
   地图外真空会返回 clear（假阴性）——p4-bridge §4 的 `IsCollisionReady` 兜底仍然需要。
3. 本机制只防"出生即重叠"；**运动学壳被路线驱动进建筑**时，建筑接触仍会被 `IsGroundOnlyContact` 当"地面"过滤
   → 不锁存、只做穿透修正（视觉上会穿模）。根治需要建筑单独物理层或路线侧 clearance 校验，本轮不动 `src/world/**`，
   列为残留风险（§7.5）。

### 7.3 C：`Traffic` 层不纳入运动学接触过滤（决定 + 约束 + 检测）

决定：**保持** `KinematicGroundContactLayers = Road|Terrain`，不把 `Traffic(16)` 加进去。理由：两车壳接触就是
"事故"语义，必须锁存；若把 Traffic 当"地面"过滤，AI 车会互相穿过且永不进入动力学，与 §2 的接管契约冲突。

**Director 必须保证运动学壳互不重叠**：按资产库最长壳 9.16 m / 最宽 2.46 m，建议生成点
**纵向 ≥ 6.5 m、横向 ≥ 2.4 m**（sim-core 侧的间距约束）；变道/路口汇入时用同一约束，而不是让桥接去过滤。

**检测手段（已验证）**：`IsSpawnPoseClear` 的 shape query mask 含 `Traffic`，能报出与**已存在的壳**的重叠并分类：
`R7 shape-query-detects-shell-overlap: PASS | ... layer=16 traffic name=TrafficShell_700`。
Director 可在 `SpawnShell` 前用它做最后一道检查（新壳位姿与既有壳不重叠）；该断言也证明分类器覆盖 `traffic` 桶。

### 7.4 本轮改动与复现

改动：

- `src/traffic/TrafficPhysicsBridge.cs`：新增 `TryResolveSpawnPose` / `IsSpawnPoseClear` / `AutoSnapSpawnToGround` /
  `SpawnGroundClearanceMeters` / 6 个出生计数；`SpawnShell` 的 `initialPose` 由 `in` 改为值传递（AutoSnap 需要改写）；
  `ResolveShellBox` 抽出尺寸退化规则。**锁存路径、事件派发、壳配置未变**。
- `src/traffic/dev/P4/Physics/TrafficPhysicsRealMapTestScene.cs`：R1 出生改用 `TryResolveSpawnPose` + 2 条新断言；
  新增 R7（建筑加载 + 20 位姿扫描 + 检测器有效性 + 壳重叠检测）；`_focus` 记录。
- `docs/ai-traffic-p4-physics.md`：§1.2/§1.3（新 API 契约）、§6.4 标注、§7（本节）。

复现（两条都必须 PASS）：

```bash
dotnet build "Bus Driver.csproj"     # 0 error
EXE="D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe"
"$EXE" --path . --headless --fixed-fps 60 scenes/dev/TrafficPhysicsBridgeTest.tscn   # checks=81 failed=0
"$EXE" --path . --headless --fixed-fps 60 scenes/dev/TrafficPhysicsRealMapTest.tscn  # checks=36 failed=0
```

真实图测试仍约 **2 s**（`--fixed-fps 60` 无头按最快速度跑）；连续两次运行除 `buildMs` 外 PASS/FAIL 行逐字相同。

### 7.5 本轮残留风险

- **运动学壳被驱动进建筑**：§7.2 限制 3 —— 出生过滤挡不住"路线本身穿过建筑"，需建筑独立层或路线 clearance（未做）。
- **`IsCollisionReady` 真空假阴性**：未加载 chunk 处 `IsSpawnPoseClear` 返回 clear，仍依赖 p4-bridge §4 的
  `IsCollisionReady` 兜底；Director 集成时要接。
- **出生抬升**：`solverLiftMax=1 cm`（外加 4 cm 余量）→ 车壳视觉离地约 5 cm；若将来要求轮胎外观贴地，
  应改为按轮胎接地点而不是盒底，或把 1 cm padding 降到 0 并用更多探测点覆盖（当前值是为 0 穿透的保守选择）。
- **多形状/多盒壳**：`TryResolveSpawnPose`/`IsSpawnPoseClear` 只查单 BoxShape；`TrafficModelInfo` 已有
  `CollisionBoxes`（多盒来源），未来若要贴合 car body 的多个盒需同步扩展这两个 API。
- **陡坡/超高弯**：R1/R7 用 6 m/s、R3 40 km/h；更陡坡度下 5 点探测可能仍漏掉中间凸起（凸曲线最高点在探测点之间），
  当前靠 shape query 抬升循环兜底，但抬升量会变大（`SpawnSolverLiftMaxMeters` 会上报）。
- **建筑 R7 只为测量**：测试里建筑 root 是临时节点，生产由 Map 的 chunk 流加载；R7 的 `SpawnBuildings=true`
  路径只是证明"检测器能在真实建筑碰撞体上正确分类"。

