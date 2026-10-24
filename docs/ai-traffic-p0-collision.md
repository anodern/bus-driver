# AI 交通 P0：车道运动学 + 有限质量碰撞壳 + 碰撞后动力学接管

**状态**：P0 通过（`TrafficCollisionTest PASS`，44/44 检查，退出码 0）
**环境**：Godot 4.8-beta1 (official) .NET / Jolt Physics（`project.godot` `physics/3d/physics_engine="Jolt Physics"`）/ net10.0
**P0.0 门禁判定**：**可行** —— `custom_integrator=true` 的壳在 Jolt 下仍按双方有限质量解算接触，且接触/冲量在 `_IntegrateForces` 入口可见；在 `_IntegrateForces` 里"先读接触→锁存→本帧不写"就能保住 Jolt 解出的首次冲量。**无需**降级到"冻结/Animatable 后解冻"或自算 TOI（设计稿 §7.1 的降级路线本次不需要启用）。
**改动范围**：仅 `src/traffic/dev/P0/`、`scenes/dev/TrafficCollisionTest.tscn`、本文件。未改动 `src/vehicle/**`、`src/world/WorldPhysicsLayers.cs`、`src/core/**`、`src/traffic/*.cs` 顶层。

---

## 1. 复现

```powershell
# 构建（0 错误硬门槛）
cd D:\Code\Godot\bus-driver
dotnet build "Bus Driver.csproj"

# P0 全量（约 40-60 s，含 P0.0 探针 + 场景 A-H）
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . --headless --fixed-fps 60 scenes/dev/TrafficCollisionTest.tscn
# 期望输出： "[P0] checks=44 failed=0" / "TrafficCollisionTest PASS"，exit 0

# 车辆动力学基线（不应被本改动影响）
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn   # 8/8 PASS

# 逐物理步 CSV 遥测（run,frame,order,phase,body,vel*,pos*,contacts,imp*,latched,note）
$env:BUSDRIVER_P0_LOG='D:\tmp\p0_trace.csv'
# 追加逐帧时间线窗口打印到 stdout
$env:BUSDRIVER_P0_TRACE='1'
```

**可重复性**：固定 `--fixed-fps 60` + 固定初始位姿，连续两次运行（run3/run4）B/C/D 全部打印行逐字节相同（`diff` 为空），P0.0 六个 run 的冲量/速度数值也逐位相同。本文件所有数值均可在 `run3.log` 中复核。

---

## 2. P0.0：引擎行为实测（门禁）

### 2.1 探针设计

`P0TimingProbe.RunAsync()` 在独立平地（friction=0、双方 gravity_scale=0、damp=Replace 0）上跑 6 个 run，壳 mass=1500 / 盒 `(2.0,1.6,4.5)` 目标 +Z 8 m/s 起步，玩家 mass=12000 / 盒 `(2.5,3.0,12.0)` 以 -25 m/s 迎撞。理论完全非弹性共同速度 `(1500·8 + 12000·(-25))/13500 = -21.333 m/s`；壳 Δv≈-29.33，玩家 Δv≈+3.67（动量守恒）。每个 run 记录 `_PhysicsProcess`（PP）与 `_IntegrateForces`（IF）入口速度/姿态、`GetContactCount()`、逐接触 `GetContactImpulse()` 求和、`body_entered` 信号、锁存状态与写次数。

| run | custom_integrator | 写目标的回调 | 锁存方式 |
|---|---|---|---|
| 1 | false | `_IntegrateForces` | IF 内 `GetContactCount()>0` |
| 2 | **true** | `_IntegrateForces` | IF 内 `GetContactCount()>0` |
| 3 | true | `_PhysicsProcess` | 仅 `body_entered` 信号 |
| 4 | true | `_IntegrateForces` | 不锁存（负对照） |
| 5 | false | —（自由落体，验证重力） | — |
| 6 | true | —（自由落体） | — |

### 2.2 时序证据（run1，物理帧 = 引擎 60 Hz 步）

同一物理帧内回调顺序（f=58）：

```
#283 IF   player vel=(0,0,-25.00) pos z=16.25 contacts=0
#284 IF   shell  vel=(0,0,  8.00) pos z= 7.47 contacts=0 write      <- 壳在 IF 里写车道速度
#285 IFW  shell  ... after_write
#286 PP   shell  ...                                                <- _PhysicsProcess 在 IF 之后
#287 PP   player ...
```

**结论 1：`_IntegrateForces` 先于 `_PhysicsProcess`**（本版本/Jolt 下，不能反过来假设）。

首次接触帧（f=60，冲量已施加的那一步之后）：

```
#293 IF   player vel=(0,0,-21.33) contacts=4 imp=(0,0,+43918.3)     <- 进入 IF 时速度已是碰撞后值
#294 SIG  player body_entered:shell                                  <- 信号夹在两个 body 的 IF 之间
#295 IF   shell  vel=(0,0,-21.33) contacts=4 imp=(0,0,-43918.3)      <- 壳 IF 入口读到接触与冲量
#296 LATCH shell ... latched=1 if_contact                           <- 锁存，本帧不写
#297 SIG  shell  body_entered:player
#298 PP   shell  vel=(0,0,-21.33)                                    <- PP 在 IF 之后，此时已锁存
#299 PP   player ...
```

**结论 2：接触与累积冲量在"冲量已施加的那一步之后"的 `_IntegrateForces` 入口可见**（`GetContactCount()=4`、`GetContactImpulse()` 求和 = ±43918.3 N·s），前提是 `ContactMonitor=true` 且 `MaxContactsReported>0`。因此我们**无法阻止**首次冲量被 Jolt 施加（也不需要阻止），要做的是"看到接触后绝不再写目标速度"。

**结论 3：`body_entered` 信号到达时机在同一帧的 IF 阶段之间（#294），对"别的 body"可能早于其 IF，但不可作为唯一锁存依据**（见 run3 的量化破坏）。

### 2.3 结果

| run | custom | 写目标 | 锁存 | impactFrame | contacts IF/PP | impulseZ (N·s) | 壳 vz 撞击时 | 壳 vz 稳定 | 玩家 vz 终值 | Δp_z | 接触后写次数 |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 1 | false | IF | IF-contact | 60 | 4 / 4 | -43918.332 | -21.333 | **-21.333** | -21.333 | 0.016 | 0 |
| 2 | **true** | IF | IF-contact | 194 | 4 / 4 | -43918.332 | -21.333 | **-21.333** | -21.333 | 0.016 | 0 |
| 3 | true | **PP** | signal | 329 | 4 / 4 | -43918.336 | -21.333 | **-18.074** | -18.074 | 43999.605 | 1 |
| 4 | true | IF | **无** | 464 | 4 / 4 | -43918.332 | -21.333 | **-3.968**（末值 +7.995） | -3.968（末值 +7.995） | 234426 | 75 |
| 5 | false | —（重力） | — | — | — | — | y 4.997→0.800（drop **4.197 m**） | — | — | — | — |
| 6 | true | —（重力） | — | — | — | — | y 5.000→**5.000**（drop 0.000 m） | — | — | — | — |

解读：

- **run2 ≡ run1**：`custom_integrator=true` 没有削弱碰撞响应，冲量、共同速度、动量守恒与基线完全一致 → **有限质量响应成立**。
- **run3（PP 写 + 信号锁存）**：信号锁存晚了整整一个写窗口，接触后仍写了 1 次目标速度，把首次冲量结果从 -21.333 改写为 -18.074（**误差 3.26 m/s ≈ 15%**），且 Δp 从 0.016 恶化到 43999.6。→ **生产桥接禁止"在 `_PhysicsProcess` 写目标 + 只用 `body_entered` 锁存"**。
- **run4（不锁存）**：接触后连续 75 次把速度写回车道上目标，最终壳以 +7.995 m/s 继续"按车道走"，动量 Δp=234426 → 这正是"写速度造出来的假响应"，P0 断言必须能抓到它（本原型用 `WritesAfterContact`、`writesAfterContact=0` 与动量窗口区分）。
- **run6**：`custom_integrator=true` 时默认重力/阻尼确实被屏蔽（自由落体 90 帧零位移）；**但碰撞响应仍在**（run2）。接管时必须在同一 body 上关掉它（本原型 `EnterDynamic()` 置 `CustomIntegrator=false; GravityScale=1`，不重建 body/shape）。

### 2.4 版本/API 实测记录

- `RigidBody3D._IntegrateForces(PhysicsDirectBodyState3D state)` 在 4.8 C#（GodotSharp）存在且每物理步被调用，先于 `_PhysicsProcess`。
- `PhysicsDirectBodyState3D.GetContactCount()` 需要 `RigidBody3D.ContactMonitor=true` 且 `MaxContactsReported>0`；实测接触帧返回 4，无接触帧 0。
- `GetContactImpulse(i)` 返回 `Vector3`（世界系累积冲量），双方符号相反（壳 -43918.3 / 玩家 +43918.3）。**它在 IF 入口读到的是上一步已经施加的冲量**，因此它同时是"接触标志"和"真实物理响应证据"。
- `body_entered` 的 C# 委托参数是 `Node`；信号在物理帧内、IF 回调之间触发，不是独立阶段。
- `CustomIntegrator=true` 时 `GravityScale`/阻尼不参与积分（run5 vs run6）。
- 位移/速度写入必须在 IF 内对该步生效：run1/run2 的 f=59 IF 写 +8 m/s 后，Jolt 用 +8 m/s 的壳速度与 -25 m/s 的玩家解出 -21.333，说明"命令作用于紧随其后的 Jolt 步"。

---

## 3. P0 原型场景（A–H）

场景脚本 `src/traffic/dev/P0/TrafficCollisionTestScene.cs` + 场景 `scenes/dev/TrafficCollisionTest.tscn`。壳为 `TrafficShellBody`（生产壳原型：车道命令、epoch、F 锁存、初始重叠诊断），玩家为独立简化 `RigidBody3D`（**不改** `VehicleController.CollisionMask`，见 §5 风险 1）。地面 friction=0、双方 damp Replace 0、gravity_scale 玩家与壳无接触路径 0；壳 parked 时 y=1.0（底面离地 0.2 m，避免地面接触触发误锁存）。

### 3.1 场景数值结果（run3，全部 PASS）

**A 无接触车道运动学**（120 帧，车道 +Z 10 m/s）
```
A lane command accepted: PASS | epoch=1 target=(0,0,10)
A no contact / no takeover: PASS | contacts=0 latched=False contactFrames=0
A lane position error <= 0.50 m: PASS | err=0.000 m end=(0,1,30) expected=(0,1,30)
A no lateral drift: PASS | x=0.0000 m      A height held: PASS | y=1.0000 m
A no wheel/suspension/engine modules: PASS | non-collision children=0
A custom integrator still on: PASS | custom_integrator=True
A kinematic orientation: PASS | |angularVel|=0 rad/s stable over 120 frames
```

**B 低速正撞 20 km/h**（玩家 5.556 m/s，壳静止，理论共同 -4.938 m/s）
```
B contact happened: PASS | firstContactFrame=906 contactFrames=195 firstImpulse=(0,0,-7192.869)
B shell gets finite velocity: PASS | shellVz 0.000 -> -5.244 m/s (theory -4.938)
B shell delta-v >> player delta-v: PASS | |dShell|=5.244 vs |dPlayer|=0.655 (12000:1500 = 8:1)
B momentum conserved (z): PASS | dp=-0.0 kg*m/s
B real impulse evidence: PASS | firstContactImpulse=7192.9 N*s
B shell pushed off its parked position: PASS | shellZ 10.000 -> 1.460
```
（壳最终 -5.244 略超理论 -4.938，是 Jolt 多步接触求解的轻微弹性/分离；动量 Δp=0 说明不是"凭空加速"。）

**C 高速正撞 70 km/h**（玩家 19.444 m/s，理论 -17.284 m/s）
```
C contact happened: PASS | firstContactFrame=1021 contactFrames=269 firstImpulse=(0,0,-25175.035)
C shell gets finite velocity: PASS | shellVz 0.000 -> -17.492 m/s (theory -17.284)
C player decelerated by finite amount: PASS | playerVz -19.444 -> -17.258 m/s, delta=2.186
C momentum conserved (z): PASS | dp=-0.1 kg*m/s
C real impulse evidence: PASS | firstContactImpulse=25175.0 N*s
```

**D 偏心侧撞**（玩家在 x=+2.0 撞击壳侧后方，横向偏移大于半车宽）
```
D contact happened: PASS | firstContactFrame=1177 contactFrames=261 firstImpulse=(0,0,-15072.805)
D shell gains angular velocity: PASS | max|angularVel| first10=4.1184 rad/s all=4.1184
D yaw change non-zero and finite (0.5 s window): PASS | yawDelta(0.5s)=1.7442 rad (99.93 deg)
   yawDelta(full)=7.3344 rad (420.23 deg, multi-turn tumble is physical) yawEnd=1.0512
D yaw stays finite (no NaN/inf): PASS | fullWindowYawDelta=7.3344 rad
D real impulse evidence: PASS | firstContactImpulse=15072.8 N*s
D shell still has bounded speed: PASS | |v|=15.566 m/s
```
> 说明：整段窗口 yaw 变化 420° 是盒形壳被侧撞后**真的翻滚**（4.12 rad/s 持续约 1.8 s），不是数值发散；因此"有限"判据用碰撞后 0.5 s 窗口（1.74 rad），另加全程 `|yawDelta|<20 rad` 且非 NaN/Inf 的有限性检查。

**E 追尾**（壳 +5 m/s 沿车道，玩家 15 m/s 追撞，理论共同 13.889 m/s）
```
E contact happened: PASS | firstContactFrame=1368 firstImpulse=(0,0,12945.394)
E shell accelerated forward: PASS | shellVz 5.000 -> 14.123 (theory 13.889)
E player slowed down: PASS | playerVz 15.000 -> 13.860
E momentum conserved (z): PASS | dp=0.1 kg*m/s
E real impulse evidence: PASS | firstContactImpulse=12945.4 N*s
```

**F 接管锁存 + 旧 epoch 命令无效**（碰撞后桥接层持续下发 +30 m/s 车道目标）
```
F shell latched on contact: PASS | latched=True latchFrame=1514 reason=if_contact(contacts=4, impulse=7192.9)
F post-collision lane commands rejected: PASS | postLatchAttempts=97 acceptedAfterLatch=0 (preLatchApplied=54)
F old epoch commands rejected: PASS | rejectedStale=98
F no lane write after latch: PASS | wroteAfterLatch=False writesAfterContact=0
F next step velocity is physics result, not lane value: PASS | vz@latch+1=-4.807 (physics -4.938); lane target +30
F velocity never snapped back to stale lane target: PASS | final vz=-5.254
F latch snapshot recorded: PASS | trace frame=1515 latchFrame=1514
```

**G 初始重叠诊断**（出生即与玩家盒重叠 0.15 m）
```
[P0] shell INITIAL_OVERLAP @f=1614 (spawn f=1613): contacts=4 impulse=0.0 N*s pos=(0,1,9.92)
     vel=(0,0,0) -- spawned intersecting another collider; Jolt resolves it with penetration correction.
     Fix the spawn/route layering, do not ignore.
G initial overlap detected with explicit diagnostic: PASS
G overlap is not silent penetration: PASS | firstContactFrame=1614 contactFrames=59 contactsNow=4
G overlap diameter reported: PASS | contactsAtOverlap=4 impulse=0.0 N*s
```

**H 质量 1e6 对照（"无限质量"检测器，不是合格路线）**
```
H: INFINITE_MASS_DETECTOR shellMass=1000000 shellDelta=0.0677 m/s playerDelta=5.6390
   impulse=66464.4 N*s fired=True (this is the expected FAILURE signature, NOT a qualified route)
H detector flags infinite-mass shell: PASS | shellDelta=0.0677 (<0.2 expected), playerDelta=5.6390
H infinite-mass signature is distinguishable from B: PASS | H shellVz=-0.0677 vs B theory -4.938
```
> 该场景**故意**展示错误行为（壳几乎不动，玩家像撞墙）并验证断言能识别；它本身不计入通过路线。生产桥接若出现该签名（壳 Δv < 0.2 m/s 且玩家 Δv 近似全部）即说明壳被当成无限质量。

### 3.2 断言如何区分"真实物理响应"与"我们写速度造出来的假响应"

1. `FirstContactImpulse`（`GetContactImpulse` 求和）必须非零且与 Δp/质量比自洽（B: 7192.9 N·s / 1500 kg = 4.795 m/s ≈ 壳实测 Δv）。
2. 动量窗口只覆盖锁存之后的帧：`dp = m_shell·Δv_shell + m_player·Δv_player ≈ 0`（容差按场景动量规模给，实测 |dp| ≤ 0.1 kg·m/s）。
3. `WritesAfterContact == 0` 且 `WroteAfterLatch == false`（如果桥接在接触后写速度，这里立刻非零 —— run4/run3 的对照）。
4. 质量比检查：`|Δv_shell| / |Δv_player| ≈ m_player/m_shell = 8`（B 实测 5.244/0.655≈8.0）。
5. H 场景作为反向检测器：无限质量签名（壳 Δv≈0.068，玩家 Δv≈5.64）必须被标记。

### 3.3 首跑失败与修正记录（保持透明）

首跑 `EXIT=1`，`checks=39 failed=3`，均为**测试代码 bug**，非引擎行为问题：

1. **D `ArgumentOutOfRangeException`**：用引擎帧号（1177）直接当 `List` 下标（`shellTrace[impactFrame-1]`）。修正为 `SnapshotAt(trace, frame)` 按帧查找，并新增 `UnwrappedYawDelta()`。
2. **D yaw 断言过严**：原断言要求全程 `|yawDelta| < π`，但盒形壳侧撞后会连续翻滚 420°，物理上正确。改为"碰撞后 0.5 s 窗口内 `0 < |Δyaw| < 2π`"+"全程 Δyaw 有限（<20 rad，非 NaN/Inf）"。
3. **F `post-collision lane commands rejected` 误计数**：原实现把碰撞**前**的正常车道命令也算进"应被拒绝"，且从第 20 帧就把目标设成 +30 m/s 导致壳主动撞向玩家。改为：碰撞前下发正常目标（停在车道），**锁存后**才开始下发过期/新目标，分别统计 `postLatchAttempts/acceptedAfterLatch`；`vz@latch+1` 断言容差从 ±4 收紧到 ±2.5（实测 -4.807 vs 理论 -4.938）。

修正后连续两次运行 44/44 PASS、D/F 数值逐字相同。

---

## 4. 对生产桥接 `src/traffic/TrafficPhysicsBridge.cs` 的要求清单（P0 证据支持，硬性）

**壳的物理配置（创建时）**
1. `RigidBody3D`，显式 **有限** `Mass`（示例 1500 kg）与由形状+质量推导的有限惯量；禁止 `Freeze=true`、禁止无限质量/惯量。
2. 简化**凸形**碰撞体（单 `BoxShape3D` 或少量凸形组成的 Compound），尺寸覆盖整车外廓（示例 2.0×1.6×4.5 m）；不要用 trigger 层做碰撞。
3. `Freeze=false`、`CanSleep=false`、`ContinuousCd=true`、damp 用 `DampMode.Replace` 且为 0。
4. **`CustomIntegrator=true`**、`ContactMonitor=true`、`MaxContactsReported>=8`（否则 `GetContactCount()` 恒 0）。
5. 物理层 = `WorldPhysicsLayers.Vehicle`；mask 至少包含 `Road|Terrain`，并包含 `Vehicle`（壳与壳/玩家互撞）；**不得**通过改玩家 `VehicleController.CollisionMask` 来"顺手解决"（本次 P0 未动，需另行决策，见风险 1）。
6. 无接触时不挂载轮胎/悬架/发动机节点（A 场景断言 `non-collision children=0`）。

**每物理步（唯一允许的驱动点）**

7. 车道目标速度**只在 `_IntegrateForces(PhysicsDirectBodyState3D)` 内**写 `state.LinearVelocity` / `state.AngularVelocity`（角速度是世界空间角速度，用最短旋转；不得把 yaw 当角速度、不得写 `Transform`）。
8. 同一回调**先读接触**：`state.GetContactCount()>0` 或逐接触 `GetContactImpulse(i)` 非零 → **立即锁存并 `return`（本帧不写）**；顺序必须是"读接触 → 判断锁存 → 才可能写"，禁止"写→再查"。
9. **禁止**把车道目标写到 `_PhysicsProcess`；`body_entered` 信号只可用于日志/诊断，不能作为唯一锁存路径（run3：PP+信号方案使首次冲量损失 15%）。
10. 命令要"作用于紧随其后的 Jolt 步"：在 IF 内写入即对下一步生效（run1/run2 已证明碰撞用该速度解算）。
11. 车道运动学期间不得改 `Transform`、不得 `ApplyCentralImpulse`/`ApplyTorque`，避免与 Jolt 重复施加冲量。

**锁存（DynamicIncident）与接管**

12. 锁存时记录：帧号、接触数、累积冲量、锁存前速度、epoch；递增 epoch，此后**所有旧 epoch 命令返回 `false`** 且计数 `RejectedStale`；锁存后新命令一律拒绝并计数（F 场景 97 次全拒）。
13. 接管在**同一 body/shape 上**完成：`CustomIntegrator=false`、`GravityScale=1`（同一帧，不删 body、不换 shape、不改 layer/mask、不改 Mass），禁止"接触回调后解冻/重建"冒充首次冲量。
14. 接管后**不得再写** `LinearVelocity/AngularVelocity`，速度/角速度/位姿完全交给 Jolt（保留其解出的结果）。
15. 初始重叠检测：`contacts>0 && frame <= spawnFrame + 2` → 打印 `INITIAL_OVERLAP` 诊断（接触数/冲量/位置/速度）并上报，**不允许静默穿透**（G 场景）。
16. 需要可观测量：每步可导出 `target/actual velocity、contacts、impulse、latched、epoch`（本原型 `P0Timeline` CSV：`run,frame,order,phase,body,velX..velZ,posX..posZ,contacts,impX..impZ,latched,note`）。

**验收自查**

17. 无接触路径不得启用整车动力学（custom integrator 保持 true）。
18. 桥接自测至少包含：正撞（B/C）、侧撞（D）、追尾（E）、接管后旧命令无效（F）、初始重叠诊断（G）、无限质量检测（H 签名）。

---

## 5. 残留风险

1. **玩家碰撞掩码**：`VehicleController.cs:173` 当前 `CollisionMask=Road|Terrain|Trigger`，**不含 vehicle 层**。P0 的"玩家"是独立简化刚体。真实玩家撞 AI 壳需要把 vehicle 层加入玩家 mask（或单独通道），这是车辆物理 owner 的改动决定，P0 未验证玩家控制器自身 `_IntegrateForces` 与壳碰撞响应的组合行为 → **需后续 P1 验证**。
2. **一阶碰撞**：P0 只验证"玩家→单壳"。链式（壳被撞后又撞第二辆车/墙）时，第二段接触是否也满足"冲量可见→锁存"未测；预计同机制，但需要多体场景确认。
3. **接触可见滞后一个物理帧**：`GetContactImpulse` 在触发冲量那一步的**下一步** IF 才可见（步内无法感知）。因此"锁存前的最后一次写入"发生在冲量步之前，属正常车道驱动；但在同一物理步内若壳既是"被写目标"又恰与第三方接触，写目标仍可能参与该步求解 —— 需要多体测试确认不会把第三方冲量结果覆盖（本次 run2/场景 B–F 均未出现）。
4. **穿透/薄体**：`ContinuousCd=true` 已开，但极高速（>100 km/h）撞薄障碍物仍可能 tunneling；壳形状要保持足够厚度（≥1 m）。
5. **custom integrator 下无阻尼**：车道目标必须每步维持（目标 0 时速度不会自动衰减）。如果上层以为"停止下发就会停车"，壳会保持速度 → 桥接需明确"停车=下发零速度"。
6. **初始重叠被锁存**：G 场景中出生重叠（impulse=0）会触发接管；桥接必须用 `INITIAL_OVERLAP` 诊断与真实碰撞区分（诊断已实现，但"是否在重叠时拒绝锁存"留给上层策略）。
7. **性能**：`CanSleep=false` + `ContactMonitor=true` 的壳在静止时仍每帧回调；少量壳（P0 规模）无问题，大规模需实测（可考虑按距离切 `PhysicsProcess`/降频刷目标，但不能切 `_IntegrateForces` 的接触读取）。
8. **重力接管瞬间的小跳变**：接管帧把 `GravityScale` 从 0 变 1 并关闭 custom integrator，实测 B–F 无可见跳变，但极低速擦碰时需关注。
9. **Jolt 版本行为**：本 P0 结论绑定 task 描述的 4.8-beta1 + Jolt；升级 Godot/Jolt 后应重跑本场景（门禁回归）。

---

## 6. 文件清单

| 文件 | 作用 |
|---|---|
| `src/traffic/dev/P0/P0Timeline.cs` | 逐物理步采样记录 + 时间线窗口打印 + CSV 导出 |
| `src/traffic/dev/P0/P0ProbeBody.cs` | P0.0 探针刚体：PP/IF 双回调打点、可选写目标、IF/信号锁存 |
| `src/traffic/dev/P0/P0TimingProbe.cs` | P0.0 六 run 门禁（基线/候选/最差/负对照/重力对照）与判定 |
| `src/traffic/dev/P0/TrafficShellBody.cs` | 生产壳原型：车道命令、epoch、IF 内接触锁存、同 body 接管、初始重叠诊断 |
| `src/traffic/dev/P0/StraightLane.cs` | 单 lane 直线参数（不依赖车道图模块） |
| `src/traffic/dev/P0/TrafficCollisionTestScene.cs` | 场景 A–H 断言与 PASS/FAIL/退出码 |
| `scenes/dev/TrafficCollisionTest.tscn` | 无头入口场景 |

日志：`D:\Code\Godot\_p0logs\run3.log`（全量输出）、`p0_trace.csv`（4375 行逐物理步遥测）。
