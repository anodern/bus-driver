# 评分对等报告（Scoring Parity Report）

> 状态：**S5 部分完成（2026-11-12）**——事件级对照与实现状态表已完成；原版「同一任务同一操作序列」的逐事件金标对照**尚未执行**（缺少原版运行录像/可复现的操作脚本）。本文不把 `inference` 当 `observed`，也不把未执行的金标比对写成已通过。
>
> 关联文档：[`scoring-development-plan.md`](./scoring-development-plan.md)（目标与 S0–S5 里程碑）、[`scoring-events-exe-recon.md`](./scoring-events-exe-recon.md)（23 事件取证）、[`busdriver-exe-recon.md`](./busdriver-exe-recon.md) §3.9–3.15、[`parity-checklist.md`](./parity-checklist.md) M3-09/11/12/13/23。

## 1. 方法与证据等级

| 等级 | 含义 | 本报告中的用途 |
|---|---|---|
| `observed` | 反汇编/实机数据直接看到（常量、表、分支、真实存档） | 分值、质量比例、冷却、插入规则、`time` 空串等 |
| `inference` | 由调用点/上下文推断，未逐条对照玩法 | 触发条件、事件语义、监狱线乘客补 0 |
| `unknown` | 无证据，不实现也不冒充 | `0x04` 发出点、`0x15` 玩法语义、评级阈值比较、`_rand()` 分支 |

结论标记：**已实现**（代码 + 测试断言）、**部分实现**（规则在目录/账本中，但无触发源）、**未实现**（无证据或有证据但未接入）。

## 2. 事件分值对照（23 条）

| 事件 | 原版分值 | 证据 | Godot 状态 | 说明 |
|---|---|---|---|---|
| `0x00` 可变误停 | `value × −100` | inference（中） | **已实现**（触发为项目定义） | `RouteSession.ReportWrongStop` 按每站计数下发，同站升级 −100/−200…；监狱线过滤。2026-11-13 反编译 `FUN_0049a240`：原版 0x00 是在**正常停站处理**路径发出的（本站标志 `[ctrl+0xDC][stop] != 0` 且 `ROUND(f[ctrl+0x7C] + 0.5) > 0`，值 = `f[ctrl+0x7C]`，发出后清零；下一站时该计数被 `min(全局计数, bus_line_data+0x198)` 重置）；原版误停行为无证据，本仓把同一「每站计数 × −100」规则形状用于误停，属项目定义映射。2026-11-14 进一步量化 `f[ctrl+0x7C]`：每站推进时由 `min(mission_data+0xD8[nextStop], bus_line_data+0x198)` 重新赋值（`0x49A53B`–`0x49A565`，共用每站浮点数组访问器 `0x460F30`；该访问器在 `.text` 有 47 个调用点，`mission_data+0xC8` 也用它），随后按 `[ctrl+0x8C] × dt` 衰减（`0x49AA24`–`0x49AA5B`）；0x00 门限是 `ROUND([+0x7C]+0.5) > 0`，发出后清零。即它是**每段衰减的浮点质量缓冲**，不是「误停次数」；`0xC8` 数组的写入点仍未定位 |
| `0x01` 每站扣分 | `value × −90` | observed | **已实现**（项目定义触发；每站一次；值 × −90） | 2026-11-27 接入：冲站 `RouteSession.ReportStopSkipped` / 容量遗留 `ApplyLeftBehindPassengers`。2026-11-14 反汇编 `FUN_0049a240@0x49A34D`：把当前站 `mission_data+0xC8[stop]` 的浮点元素（数组访问器 `0x460F30`）加 0.5 取整，`> 0` 即发 `0x01`（值 = 该元素），发出后仅清零该站元素；同一元素在 `0x49A8F9` 与 2.0 比较、在 `0x499F8A` 传给准点曲线 `FUN_004e24b0`，说明是每站浮点计数/质量量。发出点在正常停站路径 → **每站最多一次，不是每任务一次**；账本据此去掉 `OncePerMission` 标记。注意：该元素唯一的增量路径 `0x49ADB7`（`0xC8[currentStop] += arg × qword[0x6AB178]`）所用的常量在 shipped exe 中为 double `0.0`，其余路径只有 `0x49AC00` 的递减与 `0x49A3ED` 的清零——因此本构建里 `0x01` 曾据常量 `0.0` 推测可能不可达。2026-11-14 运行时钩子实测 `0x01` 实际发出（值 8.67、10.63），switch 分支 `0x4E0C0D` 用 `qword[0x6AB7F0] = −90.0` 缩放后落分 → `0x01` 是**变量事件**（分值 = 每站计数 × −90），账本规则已由固定 −90 改为 `variableScale −90` 并把证据升为 observed |
| `0x02` 晚点 | `−80` | observed | **已实现** | 分段倒计时归零只发一次；2026-11-14 运行时采样：两次均 −80、质量分不变 |
| `0x03` 条件扣分 | `−40` | observed（机制） | **已实现**（撞击累积器；标定项目定义） | 原版 `FUN_004f7290` 由接触求解器 `FUN_004801e0` 以「平方接触量度 × 全局缩放」调用：`[damage+0x20] += 量度`，超过 `0.5` 时 `add_score(0x03, 空串, 0.0)` 并把累加器重置为 `−10.0`（常量 `0xc1200000`）；**不是**周期计时器。本仓 `RouteSession.ReportImpact` 复现累加/阈值/重置，`RouteDriveController.OnVehicleBodyEntered` 用 `speed² × 0.01`（原版缩放 `DAT_00710374+0x20` 未取证，标定项目定义）喂入，Prison 策略拒绝；`--scoring-tests` 有 impact accumulator 组 |
| `0x04` 未暴露奖励 | `+100` | unknown | 部分实现（目录） | 发出点未知 |
| `0x05` 到站 | `+100` | observed | **已实现** | 公交线到站；2026-11-14 运行时采样：到站 +100（两次），返回地址钩子定位发出点 `0x49A0DD`（`FUN_00499c70`，vtable `+0x30`），运行时值参 0 |
| `0x06` 到站/换站 | `+100` | observed | **已实现** | 监狱线到站；监狱白名单放行 |
| `0x07` 灯号/规则轻罚 | `−10`（无冷却） | observed（分值）；语义 inference | **已实现**（项目定义触发；账本无冷却） | 2026-11-27 接入：`TrafficLightApproachTracker` 红灯 approach；2026-11-12 已定位发出点 `0x47707C push 7`（`FUN_00476d10`，唯一调用者 `FUN_004722e0@0x4722FF`）：条件含「与信号对象的距离 > 全局阈值 `[0x70D89C]`」、信号对象 `+0x6D` 字节、灯组计数/下标范围（`edi>=1 && edi<=count+1`）以及对 `[对象+0xB0]`/`[对象+0xAC]` 两个 float 的比较；事件附带一个 float 值，语义仍为 inference，故不接线。2026-11-14 运行时钩子实测 `0x07` 发出四次（每次 −10），其中 41.36 s 与 42.25 s 两次仅相隔 0.9 s → 运行时**没有** 5 s 冷却，账本据此移除 `CooldownSeconds`（原反汇编 `[ctrl+0x6C] < 0` 后置 5.0 的门控仍未解释，可能不是冷却）；用 32 条真实 id 序列回放锁进 `ScoringTests`（`retail hook: ...` 检查） |
| `0x08` actor 奖励 | `+20`，一次性 | observed | 部分实现（一次性标志） | 无触发源 |
| `0x09` 交通奖励 | `+10` | observed | **已实现**（项目定义触发） | 2026-11-27 接入：绿灯 approach；2026-11-13 本地反汇编 `FUN_004770c0@0x477217`：从 `[0x710378]` 取活动控制器，比较 actor `[+0x28]` 对象的 `+0xB0`/`+0xAC` 两个 float 与 0（`fcom` 结果有序即发），调用时值传 0（固定 `+10`），并记录 `[edi+0x9050]` 去重；两个字段的玩法语义未取证；2026-11-14 运行时采样：+10（两次、质量分不变） |
| `0x0A` 监狱偏航罚分 | `−10` | observed（静态） | **已实现**（监狱线，触发为项目定义） | 发出点 `0x4E36F3`（`FUN_004e35d0`，唯一调用者监狱控制器 tick `FUN_004e3e00@0x4E3E31`）：玩家与当前 waypoint `[ctrl+0xDC..0xE4]`（init 时由节点位置写入、quest 推进时更新）的距离平方 > 40000（200 m）时计时器 `[ctrl+0x140]` 每帧 `+dt`，`≥0` 即发 `0x0A`（值 0，固定 −10）并重置 −10；近距（≤200 m）计时器重置 −10、累加器 `[ctrl+0x128] += dt×5`（上限 25）。本仓 `RouteSession.TickPrisonOffRoute` 以「到下一 checkpoint 的距离」作 waypoint 代理，每 10 s 计时，`RouteDriveController` 仅对 Prison 调用 |
| `0x0B` 轻罚 | `−5` | inference（中） | 部分实现 | 无触发源。2026-11-13 本地反汇编复核 `FUN_004de880@0x4DE8F4`：`[actor+0x64] == 0` 且活动控制器 `vtable+0x48()` 返回 false 时 `add_score(0x0B, 空串 0x681CA7, 0.0)`；`[actor+0x64]` 与 `vtable+0x48` 的玩法语义仍未取证 |
| `0x0C` 碰撞 | `−100`，质量 `0.2/0.4` | observed | **已实现** | 玩家与 AI 交通刚体相对速度 > `0.1 m/s`、5 s 锁定；`Finished` 拒绝；2026-11-14 运行时采样：−100 且质量 A −0.2（1.0→0.71） |
| `0x0D` 可变规则罚分 | `value`，质量 `0.3/0.5` | observed（值 −50；语义 unknown） | 部分实现（变量分入口） | 监狱线放行；2026-11-14 本地反汇编 `FUN_004df500@0x4DF596`：先按 `[actor+0x68]` 类型跳过 3/4，取值初值 `FLT_MAX`（仅 `[actor+0x24]==5` 时保留）否则调 `0x51E980` 取随机量，构造位置结构（`0x650148`，tag `0x421930`）经 `0x4DF450` 调整后 `add_score(0x0D, &pos, value)`；玩法语义仍未定，不接线。2026-11-14 运行时钩子实测 `0x0D` 发出（值 −50），与变量分入口一致 |
| `0x0E` 交通违规 | `−200`，质量 `0.1/0.05` | observed（分值）/ inference（中，触发） | 已实现（场景接线） | 触发条件由 `FUN_004df050` 反编译核实：跨过信号化路口时比较所经信号组状态，`state != 期望*2+1` → `−200`。Godot：`TrafficRuleTracker`（核心层几何越线检测）+ `TrafficSignalController.GetGroupState`（与 AI 信号灯同一相位源），`RouteDriveTestScene` 从车道图建表（bus1 实测 `approaches=379 plans=70`）并交 `RouteSession.ReportTrafficRule`；几何行为由 ScoringTests 覆盖；2026-11-14 运行时采样：−200 且质量 A −0.1（1.0→0.9）。 |
| `0x0F` 遵守规则 | `+30` | observed | 已实现（场景接线） | 同上另一分支（`state == 期望*2` 且 `actor+0x28[+0x148] != −1` → `+30`）；路由与 `0x0E` 共用 tracker，ScoringTests 断言 `+30` 与质量分不变。 |
| `0x10` 可变规则奖励（实为碰撞严重度） | `−50 / −100 / −200`（值即分值），质量无扣减（实测） | observed（分值/阈值） | 部分实现（变量分入口） | 监狱线放行。2026-11-14 本地反汇编：回调 `0x4740F0`（注册在 `[obj+0x64]`，`ret 0x10`）处理两个碰撞对象（类型 1/3/4），经 `vtable+0x50` 取位置、相减后 `0x456000` 求长度，再由 `0x474070` 按阈值映射：> `26.8224 m/s`（60 mph）→ `−200`（`@@ui_vehicle_crash_high@@`）、> `8.9408 m/s`（20 mph）→ `−100`（`@@ui_vehicle_crash_medium@@`）、否则 `−50`（`@@ui_vehicle_crash_low@@`），`add_score(0x10, &msg, value)` 发出后置 `[obj+0x238]=3.0`；本仓无该 actor 崩溃回调层，玩家碰撞仍走 `0x0C`；2026-11-14 `add_score` 钩子实测一次碰撞连续 9 次 `value=-100`（同一碰撞多次上报，故回放按 9 次减分锁定） |
| `0x11` 里程·无碰撞 | `+15` | observed | 部分实现（目录） | 当前里程节拍只授 `0x14` |
| `0x12` 里程·无违规 | `+40` | observed | 部分实现（目录） | 同上 |
| `0x13` 里程·无不满 | `+90` | observed | 部分实现（目录） | 同上 |
| `0x14` 里程 | `+170` | observed | **已实现** | 累计 > `1609.344 m` 每任务一次（标志复位点 unknown） |
| `0x15` 停靠精度奖励 | `value`（0–60） | observed | **已实现**（触发为项目定义） | 发出点 `0x4E231A`（`FUN_004e2150`）：对玩家与下一站标记的局部系偏移/航向差做三段 falloff（`FUN_004e20f0`：横向 0.25→0.5 m、纵向 1.0→2.5 m、航向 11→23°，各 20 分），求和后 `add_score(0x15, value)`；实测 52.48/55.91/58.48/60.0，与「完美对位 = 60」一致。调用者 `FUN_004e1de0`（公交线每帧引导）取时刻表下一站标记位置 + (0,5,0)，并从玩家对象取 7 个 float（位置+四元数）比较。本仓 `RouteSession.ReportStopPrecision` 用同样三段 falloff（`ComputeStopPrecisionValue`）在到站接受时记录 0x15（原版走接近过程，本仓在到达时一次，属项目定义触发）；`ScoringTests` 断言公式边界与总线/监狱策略行为 |
| `0x16` 开门提示 | `0`（空操作） | observed | **已实现**（空操作 + 监狱转发） | 发出点 `0x4E241E`（`FUN_004e2340`，开门提示拼 `@@ui_open_door_prefix/suffix@@`）；运行时值恒 0 |

统计：**已实现 11 条**（`0x00/0x02/0x03/0x05/0x06/0x0A/0x0C/0x0E/0x0F/0x14/0x15`，另 `0x16` 为空操作；其中 `0x00`、`0x03` 与 `0x15` 的**触发条件/标定**为本仓项目定义映射，见各行说明）、**部分实现 11 条**、**未实现 0 条**（未取证的规则不做实现，故不列“未实现”冒充）。

## 3. 质量分与汇总

| 项 | 原版 | Godot | 证据/状态 |
|---|---|---|---|
| 质量分量 | `A/B` 每秒 `+0.002`，夹 `[0,1]` | 与之一致 | observed |
| 比例扣减 | `0x0C` `0.2/0.4`；`0x0E` `0.1/0.05`；`0x0D` `0.3/0.5`（`0x10` 无质量扣减，2026-11-14 交叉验证） | 与之一致 | observed（比例值）/ inference（事件触发） |
| 显示分 | `(A+B)×0.5` | 一致 | observed |
| 罚分/奖励累计 | `+0x44/+0x48/+0x5c/+0x60` | `Penalty/Bonus` 累计与次数 | observed |
| 最终分 | `clamp(奖励 − 罚分, −9999, 100000)`，写 `mission_data+0x68` | `ScoreLedger.FinalScore` 相同钳制，贯通 HUD/结算/存档 | observed |
| 结算评级 | 结算数据单元 `[game+0x37C]+0x34` 在构建结算列表（`0x4E2EB0`，监狱 vtable `+0x40`）末尾调用 `FUN_004e06e0`，向该单元写入四个整型值 `{2, 20, 200, 2000}`（名字 `base_mission_ctrl_u`，`FUN_004e4890` 逐个写入）；`FUN_004e06e0` 本身只创建/替换单元并写这四个值，**未发现比较点**；名字指针 `0x69CF88` 在 `.text` 仅两处立即数引用（`0x4E0784` 写、`0x6436F5` 名字哈希初始化），哈希 `0x900290e2` 写入 `[0x70DEEC]` 后无读取者 | 不实现、不伪造 | unknown（值已 observed，语义/比较 unknown） |

## 4. 准点分与里程

| 项 | 原版 | Godot | 状态 |
|---|---|---|---|
| 缺 `time_limit`/`bonus_time_limit` | 打印警告、返回 0 | 返回 0 | observed |
| `elapsed >= L+B` | 0 | 0 | observed |
| 奖励曲线 | `ROUND(100·(1−q)^1.5)`，`q=clamp((elapsed−L)/B,0,1)` | `floor(100·pow(1−q,1.5)+0.5)`，airport1 实测 `275s→65`、`300s→35` | observed |
| 里程节拍 | `acc > 1609.344` 时取首个启用维度，随后四维全置 1、`acc=0` | 累计 > `1609.344 m` 授 `0x14 +170` 一次 | 部分（维度优先级已按 recon 实现；标志复位点 unknown） |

## 5. 线路策略（监狱线白名单）

- 原版 `prison_mission_ctrl` 的 `add_score` 包装器（`0x4E2FC0`，vtable `0x69D408`）按 22 字节索引表只放行 `{0x06, 0x0A, 0x0D, 0x10}` 与 `>0x15`。
- Godot `MissionScoringPolicies.Allows` 逐条实现该白名单；`--scoring-tests` 用新账本遍历 `0x00`–`0x16`，接受集合必须恰为 `{0x06,0x0A,0x0D,0x10,0x16}`（`0x16` 属转发空操作）。
- 真实线路：`prison1/3/4` 装配通过；错误站与碰撞在监狱线不扣分但仍抛会话事件（行为与白名单一致）。到站流程按 `FUN_004e27f0` 证据改为 checkpoint drive-through（2026-11-13）：进入 `ArrivalRadius` 即清点（`0x06` `+100`），无停靠/车门/等待。

## 6. 结算与存档

| 项 | 原版 | Godot | 状态 |
|---|---|---|---|
| 结算行 | 实机截图（m02237/m02238，bus1 线路）标题「完成」：四行双列 + 独立总分框——运送乘客 20 \| 1000、准点率 97% \| 970、驾驶加分 7 \| 409、驾驶处罚 0 \| 0、总分 2379；结算数据单元 `[game+0x37C]+0x34` 由控制器 `+0x40` 槽构建（observed：公交线 `0x49A100` 写乘客/用时/奖励/罚分四行，监狱线 `0x4E2EB0` 写后三行、无乘客行），末尾 `FUN_004e06e0` 追加评级四值（截图未显示评级） | 柴油 5 行（乘客 / 准点率 / 驾驶加分 / 驾驶处罚 / 总分）+ 电动 7 行（+2 能量）；S2 六行分类明细为 project-defined 扩展（原版无对应行）；12 语言 | 已实现（observed 布局与公式；监狱「无乘客行」按 `0x4E2EB0` 观察落地：Prison 面板 4 行 / 电动 6 行） |
| 总分公式 | `TotalScore = PassengersTransported×50 + PunctualityScore×10 + (BonusPoints − PenaltyPoints)`；截图 2379 = 1000 + 970 + 409 − 0；顶栏「总分 409」= 运行中奖励−罚分，乘客/准点分量只在结算并入 | `RouteSession.PassengerPointsEach = 50`、`PunctualityPointsPerPercent = 10`、`ComputeTotalScore(passengers, punctuality, driving)`；`RouteDebriefing.TotalScore`；存档/高分榜/结算覆盖层使用 `TotalScore`，HUD 运行中仍用 `FinalScore`（= 奖励−罚分）；`--scoring-tests` 的 `retail debrief panel sample` 把 `ComputeTotalScore(20, 97, 409) == 2379` 钉成可执行断言 | 已实现（observed） |
| 高分榜 | 每任务 `save/<mission>.sii`，6 槽 `player_name/time/score`；截图榜 1. anodern 2420 / 2. 2379 | 相同格式解析/写入；插入规则按 `FUN_0049c110`；`time` 保持空串（实机样本 `anodern / "" / 2420`）；`score` 写 `TotalScore` | 已实现 |
| 评级 | 阈值未取证：`FUN_004e06e0` 只把 `{2,20,200,2000}` 写入结算数据单元 `base_mission_ctrl_u`，未定位比较/渲染点；实机结算截图无评级/星级 UI | 不写、不显示 | unknown |
| 存档附加字段 | 三字段固定 | 不扩展（明细/评级仅运行时） | observed（实机样本） |

## 7. 金标对照现状（S5 未完成部分）

**已有金标**：原版实机存档 `C:/Users/anodern/Documents/Bus Driver/save/schoolbus2.sii`——玩家 `anodern`、`score 2420`、`time ""`。该值证明原版同任务可产生 2420 分，但**没有对应操作序列**，不能与本项目脚本化 `RouteDriveTest`（schoolbus2 自检 220 分）直接比较；两者驾驶行为不同，差值不能归因于评分规则。

**缺口**：

1. 原版任务运行录像或逐事件操作脚本（起步、停靠、开门、发车、违规/碰撞动作）——用于逐事件比对分值。
2. ~~原版结算界面截图（乘客数/用时/奖励/罚分/准点/百分比）~~ —— 2026-11-13 已获得（m02237/m02238）：四行双列 + 独立总分框，已用于结算行与总分公式对照（见 §6）。
3. 评级/等级显示截图——用于确认 `{2, 20, 200, 2000}` 是否与结算评级相关。2026-11-12 补证：这四个值由 `FUN_004e06e0` 写入**结算数据单元**（`[game+0x37C]+0x34`，名字 `base_mission_ctrl_u`），调用点是结算列表构建函数 `0x4E2EB0` 的末尾（该函数同时写 `@@ui_passengers_transported@@` / `@@ui_mission_time@@` / `@@ui_driving_bonus@@`（奖励分+次数）/ `@@ui_driving_penalty@@`（罚分+次数）四类行）；仍未找到比较/渲染这四个值的代码，故评级语义保持 unknown。

**可执行计划**：

1. 录一条原版 `schoolbus2`（或 `airport1`）完整任务，记录每次到站时刻、晚点时刻、碰撞与最终分。
2. 在本项目用同一操作序列（脚本输入或手动），导出 `--scoring-tests` 之外的会话事件日志（`ScoreLedger.Log` 已有 `Event/Points/ElapsedSeconds/Accepted/Reason`）。
3. 按事件逐条比对，差异归入「规则错 / 触发时机错 / 数据差异」，更新本报告与 `parity-checklist`。
4. 录一条原版监狱任务（`prison1/3/4`）并截取其结算界面——用于验证监狱「无乘客行」面板、监狱总分以及 quest item/checkpoint 玩法。

**阻塞裁定（2026-11-14）**：逐事件金标比对与剩余 inference 事件语义都依赖原版运行时证据（录像/操作序列/监狱结算截图）；静态反汇编已把能确定的发出点、分值、比例、白名单、结算行与总分公式全部落地，其余不再猜测。所需产物见 §10。

## 8. 结论

- **结算总分（observed，2026-11-13）**：实机截图 2379 = 1000 + 970 + 409 − 0 验证 `TotalScore = 乘客数×50 + 准点百分比×10 + (奖励−罚分)`；顶栏运行中「总分 409」只含驾驶分。本仓已按此公式计算 `RouteDebriefing.TotalScore`，并用作结算/榜单/存档分数；`ScoringTests.RetailPanelSample` 直接断言 `ComputeTotalScore(20, 97, 409) == 2379`（以及 `0/100/1200 → 2200`），防止公式漂移。
- 已取证的 **分值、质量比例、冷却、一次性、监狱白名单、准点分公式、里程节拍、存档格式与插入规则** 均已在引擎无关层实现并有测试；`ScoreEventCatalog` 的 `Evidence` 字段与本文一致。
- **11 条事件已接入运行时触发源**（错误站、撞击累积、晚点、到站、碰撞、信号违规、遵守规则、里程、停靠精度、监狱偏航、空操作提示）；`0x0E/0x0F` 由 `TrafficRuleTracker` 的「玩家车 → 路口 approach 组」几何越线检测驱动，信号相位与 AI 车流共用 `TrafficSignalController`；其余 inference/unknown 事件（`0x0B` 等）仍无触发源或被有意留空（`0x01/0x07/0x09` 已于 2026-11-27 接入）（`0x07` 的发出点 `0x47707C` 已定位到 `FUN_00476d10` 内的距离/灯组条件，但事件语义仍是 inference，未接线）。
- **评级**：二进制里 `FUN_004e06e0` 只把 `{2,20,200,2000}` 写入结算数据单元 `base_mission_ctrl_u`，未定位任何比较/渲染点；2026-11-13 原版实机结算截图也没有评级/星级/等级 UI——按现有证据把评级视为**非玩家可见**，本仓不实现、不显示（若后续找到渲染点再补）。
- **监狱线玩法（observed，2026-11-13 反编译 `FUN_004e27f0`）**：监狱控制器 `init` 断言需要「helicopter points 的 quest item」（`mission_data+0xA8`）与「checkpoints to drive through 的 time table」（`mission_data+0xA4`），随后按 checkpoint 列表逐点初始化（`ctrl+0x4C` = checkpoint 数、`ctrl+0x50` = 当前 checkpoint 序号、位置取自 node item）。即原版监狱任务是**按顺序穿过 checkpoint 的限时任务**，没有公交线的乘客/停站语义；本仓按该证据把 checkpoint 当作「到达即清点」的 drive-through 目标（`RouteDriveController.UpdatePrisonCheckpoint`：进入 `ArrivalRadius` 立即 `ArriveAtStop` + `CompleteStop`，记 `0x06` `+100`，无停靠/车门/等待），结算按监狱 4/6 行；2026-11-14 已把 MBD `quest_point_item`（origin 0x0D）按 mission name 匹配装配进 `RouteDefinition.QuestNodeIndexes`/`QuestPointPositions`（shipped bus1：prison1=63、prison3=40、prison4=133 个节点，`--mission-tests` 断言）；直升机拾取玩法与 checkpoint 专属计分触发源仍未实现。2026-11-14 进一步反汇编 `FUN_004e3730`/`FUN_004e3e00`（`recon/dec-4e3730-quest.json`）：quest item 是**脚本化 chase 标记**——`FUN_004e3730(ctrl, dt)` 以速度 `ctrl+0x128` 沿 `mission_data+0xA8+0x8C` 的 quest 折线插值推进（`ctrl+0x134` 段索引、`ctrl+0x12C` 段内 progress 0..1、`0x4b78a0` 段长、段长 <0.0005 跳过、dt 循环直到耗尽），推进后把标记位置写到 `ctrl+0xDC..0xE4`，由 `FUN_004e3e00` 交给 0x0A 作 waypoint 并更新 HUD 目标（`0x56F980`）；速度由 `FUN_004e35d0` 调节（玩家距标记 ≤200 m 时 +5 m/s、否则 −5 m/s，上限 25）。函数内没有 `add_score` → 标记推进本身不产生评分事件；本仓 2026-11-14 按该证据实现 `RouteSession.TickPrisonQuestPath`，并用标记位置（而非到下一 checkpoint 距离）作为 0x0A 的 waypoint，`RouteDriveTest` 自检断言 prison1 有 63 个 quest 点且标记已初始化/坐标有限，公交线为 0。同日新增项目定义的可视化：`RouteDriveController.UpdatePrisonQuestMarkerVisual` 为 Prison 线路按需创建 `PrisonQuestMarker` 球体信标（unshaded 橙色、半径 1.5 m）跟随标记位置，`RouteDriveTest` 断言 beacon 可见且与标记位置误差 ≤0.05 m；这是对原版 `0x56F980` HUD 指向的本地替代，不产生评分事件。
- **`0x04` 发出点、`0x0D`/`0x10` 变量分语义、`_rand()` 分支、质量分内部衰减** 仍为 unknown，不冒充。
- S5 的“逐事件金标比对”需要原版录像/操作序列，目前**未执行**；本报告只完成事件级对照与实现状态盘点。

## 9. 复现命令

```powershell
dotnet build "Bus Driver.csproj"
dotnet run --project tools/BusDriver.Smoke -- --scoring-tests
dotnet run --project tools/BusDriver.Smoke -- --route-session-tests
dotnet run --project tools/BusDriver.Smoke -- --mission-tests
dotnet run --project tools/BusDriver.Smoke -- --save-tests
```

Godot UI 回归（需隔离用户配置，见 `scoring-development-plan.md` §6.1）：

```powershell
$env:BUSDRIVER_CONSOLE_HOME = "$env:TEMP\bd-console-parity"
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/UiResultPreview.tscn
```

## 10. 剩余阻塞与所需证据（2026-11-14）

以下项目无法仅靠静态分析闭合；每项都写明已掌握的证据、缺什么、拿到后可以做什么。

### 10.1 逐事件金标比对（S5）
- 已掌握：23 事件分值/比例/白名单/结算行/总分公式；原版实机存档 `schoolbus2.sii`（2420、`time ""`）；原版结算截图（2379 = 1000+970+409）。
- 缺少：原版**完整任务录像**（画面含 HUD 分数与到站提示）或逐事件操作序列；以及该次运行的 `save/<mission>.sii`。
- 拿到后：用 `ScoreLedger.Log` 逐条对齐「到站/晚点/碰撞/违规/里程/时限」的分值与时刻，更新 §2 与 `parity-checklist` M3-09/11/12/13。

### 10.2 inference 事件触发语义（S1）
- 已掌握：`0x01` 累加常量 `qword[0x6AB178] = 0.0`（可能不可达）；`0x03` 是**撞击累积器**（非 0.5 s 周期计时器）：`FUN_004801e0` 以「平方接触量度 × 全局缩放 `DAT_00710374+0x20`」调用 `FUN_004f7290`，`[damage+0x20]` 累加超过 0.5 发 −40 并重置 −10；全局缩放未取证，本仓以 `speed² × 0.01` 标定（项目定义）；`0x07` 发出点 `0x47707C`（`FUN_00476d10`，距离/灯组条件）；`0x09` 比较 actor `+0xB0/+0xAC` 后去重；`0x0B` 条件 `[actor+0x64]==0` 且控制器 `vtable+0x48` 为 false。2026-11-14 `add_score` 钩子直接确认 `0x01` 实际会发出（值 8.67/10.63），因此不再按「可能不可达」处理。
- 缺少：运行时能观察这些分支的状态（录像中对应动作 + HUD 分值变化），或带调试符号的原版构建（不存在）。
- 拿到后：按观察接线并在 `ScoringTests` 增加触发源用例；未拿到前保持中立、不伪造。

### 10.3 监狱 quest item / 直升机拾取玩法（S4）
- 已掌握：`FUN_004e27f0` 断言 quest item 与 checkpoint 列表；`FUN_004e3730` 为脚本化 chase 标记（`ctrl+0x134` 段索引、`ctrl+0x12C` 段内 progress、`ctrl+0x128` 速度、`0x4b78a0` 段长、`0x56F980` 更新 HUD 目标）；本仓已实现 `TickPrisonQuestPath` 并把标记位置接为 0x0A waypoint；`FUN_004e35d0` 按 200 m（`0x6FE6E4=40000`）与 `−10 s` 计时判 `0x0A`；quest 推进本身不调用 `add_score`。
- 缺少：原版监狱任务录像（显示直升机点位/箭头与 0x0A 罚分触发时刻）与监狱结算截图。
- 拿到后：按观察实现 quest 进度跟踪与 HUD 目标指引，接 `0x0A`（监狱白名单放行），并用 prison1 端到端自检回归。

### 10.4 评级值与结算数据单元
- 已掌握：`FUN_004e06e0` 仅把 `{2,20,200,2000}` 写入结算数据单元 `base_mission_ctrl_u`，无比较/渲染点；原版截图无评级行。
- 缺少（可选）：任何在原版 UI 中出现评级/星级的画面。
- 现状：按「非玩家可见」处理，不实现、不显示。

### 10.5 运行时内存采样（2026-11-14，observed）

- 方法：外部进程探针（`recon/retail_score_probe.py`，`recon/` 不入库）按控制器 vtable 扫描定位原版任务控制器，20 Hz 读取 `ctrl+0x44`（罚分 float）/`+0x48`（罚分次数）/`+0x4C`（站数）/`+0x50`（站索引）/`+0x5C`（奖励分 float）/`+0x60`（奖励次数）/`+0x70`、`+0x74`、`+0x7C`、`+0x8C`、`+0xE8` 与 `mission=[ctrl+0x20]` 的 `+0x68`、`+0xC8`、`+0xD8`；用计数器增量反推事件，录像本身无法做到逐事件对齐。
- 公交线 `schoolbus2` 自动演示两次采样（原版 2007 启动约 30 s 后自动进入任务并自行行驶）：
  - 奖励次数单调 +1 的增量实测：`+10`、`+100`、`+30`、`+100`、`+10`，以及**非整数** `+57.7087`、`+48.9385`、`+55.0736`；
  - 罚分增量实测：`−80`（到站/分段切换时，`quality_a` 不变）、`−200`（`quality_a` −0.1）、`−100`（`quality_a` −0.2）、`−10`（质量分不变）；
  - `segment_timer`（`ctrl+0xE8`）按 1 单位/秒从约 `−40` 递增，到 0 前后即发 −80；到站/换段后重置为约 `−40`；
  - `mission+0xC8` 每站浮点数组的当前站元素与 `entering_passengers` 一致（实测 9→11→0），随上客缓慢下降。
- 推断：`0x02 = −80`、`0x0E = −200`（质量 `0.1/0.05`）、`0x0C = −100`（质量 `0.2/0.4`）、`0x09 = +10` 与运行时一致；奖励侧存在非整数 variable 事件（值 > 0），分值不由固定表穷尽，因此本项目不把单次观测值（如 `+60`）硬编码为固定规则。
- 限制与副作用：计数器采样只能反推分值，无法区分 `0x05`/`0x06` 等同类同分事件；id 级证据见 §10.6。运行原版会改写 `Documents/Bus Driver/save/<mission>.sii`，本次已备份并把自动演示新增的一行高分记录清空（`recon/backup-save/`，不入库）。

### 10.6 `add_score` 钩子（id 级证据，2026-11-14，observed）

- 方法：进程内挂钩 `add_score`（VA `0x4E0B70`），把入口 `0x4E0B75` 的 5 字节指令替换为跳转到注入 stub 的 `jmp rel32`；stub 记录 `(seq, event_id, 值参, this)` 到目标进程内环形缓冲，外部脚本轮询读取；环条目 20 B，2026-11-14 起追加调用返回地址 `ret`。工具 `recon/retail_score_hook.py`（`recon/` 不入库），支持 `--launch/--attach/--dry-run`。
- 公交线 `schoolbus2` 自动演示一次完整捕获（32 条事件，任务开始到 `0x16` 提示后退出）：
  - `0x09`（33.2 s，值 0）→ +10，`0x03`（35.5、40.0 s，值 0）→ −40；
  - `0x10`（35.66–35.96 s）连发 9 次、值 −100（碰撞严重度；攻击面可能一次碰撞上报多次）；
  - `0x07`（41.4、42.3、79.2、82.4 s）→ −10；
  - 到站前后：`0x16`（48.27 s，值 0）→ 空操作，`0x15`（48.46 s，值 58.476）→ 变量奖励，`0x01`（48.62 s，值 8.6688）→ 变量 −90 缩放，`0x02`（48.62 s，值 1.0）→ −80，`0x11`（48.78 s）→ +15；
  - `0x05`（53.6、77.4 s）→ +100（到站），`0x14`（63.0 s）→ +170（里程），`0x11`（68.9、69.6 s）→ +15；
  - 第二次到站：`0x16`（72.10 s）、`0x15`（72.26 s，值 52.481）、`0x01`（72.44 s，值 10.627）、`0x02`（72.44 s，值 1.0）；
  - 末尾：`0x12`（88.76 s）→ +40，`0x0C`（88.76 s）→ −100，`0x16`（90.47 s）。
  - 另一次 40 s 捕获：`0x10`（23.5 s，值 −50）→ 碰撞严重度，`0x03`（23.5、37.0 s），`0x0D`（38.5 s，值 −50）。
- 由反汇编确认的落分常量：`0x00` `qword[0x6AB7F8] = −100.0`；`0x01` `qword[0x6AB7F0] = −90.0`；`0x02` `qword[0x6AB7E8] = −80.0`；`0x03` `float[0x66B9F0] = −40.0`；`0x14` `float[0x66BA28] = +170.0`；`0x10` 按 `float[0x66B9F4] = −100.0` / `float[0x66B9F8] = +100.0` 分支（另有 −50/−200 由事件源给定）。
- 更正（2026-11-14）：此前的 `0x21/0x22`「超表 id」是**十进制/十六进制读错**——CSV 的 `event` 列是十进制，`21`/`22` 即 `0x15`/`0x16`；`16` 即 `0x10`。因此 shipped 构建没有超出 `0x00–0x16` 的 id，账本的未知 id 拒绝对照仅覆盖外部输入。`0x16` 的“值参”不可靠（调用方传的是位型），不要按值参解释。
- 返回地址钩子（环条目 20 B，含 `ret`）：四个此前未见/未绑定的发出点已定位——`0x05` → `0x49A0DD`（`FUN_00499c70`，vtable `+0x30`，值 0）；`0x09` → `0x477217`（与文档一致）；`0x15` → `0x4E231A`（`FUN_004e2150`，值 = 两个浮点输入之和，实测 52.48/55.91/58.48/60.0）；`0x16` → `0x4E241E`（`FUN_004e2340`，开门提示拼 `@@ui_open_door_prefix@@`/`@@ui_open_door_suffix@@`，值恒 0）。`0x02`/`0x0B`/`0x0E`/`0x07` 的返回地址与文档发出点一致。
- 校验：钩子运行中游戏不崩溃；`dotnet build` 0 errors、`--scoring-tests` 363/0（0x01 由固定分改为变量分；32 条真实事件序列回放按更正后的 id 锁定 bonus 575 / penalty 3016 / final −2441，其中 `0x10` ×9 = −900、`0x15` ×2 = +110）；默认 smoke `FsSmokeRunner OK`。
- 回放还暴露 `0x07`「5 s 冷却」不成立（真实两次相隔 0.9 s 均落分），账本已移除该冷却；`0x03` 真实值参为 0（固定 −40）、`0x16` 值恒 0（空操作），均已在目录/测试中注明。
- **同一次运行的钩子/计数器交叉验证（2026-11-14，observed）**：`recon/hook_events3.csv` 与 `recon/hook_samples3.csv` 来自同一进程（12 条事件；末次样本 bonus `406.40228271484375`/count 8、penalty `−50`/count 1、quality A/B `1.0`）。把 12 条事件回放进账本得到 bonus 406（整数分；`0x15` 的 36.402 舍入为 36）、penalty 50、final 356，与零售计数器逐项一致；该运行唯一的罚分是 `0x10` −50 且质量条全程 1.0 → `0x10` 不扣质量，目录里 `0.4/0.8` 的旧推断已删除。`ScoringTests.RetailCounterCrossCheck` 锁定这组数字。
- **`0x15` 语义落地（2026-11-14，observed + 项目定义触发）**：`rea decompile 0x4e2150` 得到 `FUN_004e2150(int *ctrl)`：`in_ECX[0..2] - in_EAX[0..2]` 取两点差，`in_EAX[3..6]` 取反后经 `FUN_00456f20` 旋到目标局部系；`FUN_004e20f0(|local_24|, 0.25, 0.5, 20)`、`FUN_004e20f0(|local_1c|, 1.0, 2.5, 20)`、`FUN_0063bbe0(11,23,20)`→弧度转角后 `FUN_004e20f0(angle_deg, ...)`，三项均非 0 时 `add_score(0x15, 空串, sum)`。`rea decompile 0x4e20f0` 确认 falloff 公式：`(1 - clamp((|x| - full)/(zero - full), 0, 1)) × max`，即完美对位 60 分、超过 zero 为 0。调用者 `FUN_004e1de0` 每帧取时刻表下一站标记位置 + `(0,5,0)`、玩家对象 7 个 float（位置+四元数），再 `FUN_004d76c0(obj, 3.25)`/`FUN_004f29d0(obj)` 后调用。本仓实现：`RouteSession.ComputeStopPrecisionValue/ReportStopPrecision`（常量 `StopPrecision*Meters/Degrees`、每项 20 分），`RouteDriveController.UpdateApproach` 在到站接受后用停靠位姿与 `stop.ApproachForward` 计算横向/纵向偏移与 `StopAngleDegrees` 触发（仅公交线；监狱策略丢弃 0x15）；`ScoringTests.StopPrecisionReward` 断言 60/30/0 边界、会话 +60、Finished 拒绝、监狱过滤但事件仍抛。验证：`dotnet build` 0 errors、`--scoring-tests` 383/0。

### 10.7 剩余 inference 事件的静态证据（2026-11-14，observed）

- `0x03`：`FUN_004f7290` 每帧 `[obj+0x20] += dt`，超过 `0.5` 时把该值重置为 `−10.0` 并在活动控制器存在（`+0x3C == 0 && +0x38 != 0`）时发 `add_score(3, empty, 0)`（固定 −40）；周期约 10.5 s；唯一调用者 `FUN_004801e0@0x480765`。玩法语义仍 unknown，不接线。
- `0x07`：`FUN_00476d10` per-actor 信号更新：玩家 actor `(*game+0x50)()` 的当前信号对象 `[[actor+0x28]+0x1D4]` 类型须为 2；`FUN_004801e0(game, signal)` 的距离经 `FUN_004773f0` 量化成索引；`ctrl+0x904C` 记录上一次索引、`ctrl+0x9054` 记录上一信号对象，**同一索引/同一信号不重复发**；还需 `|FUN_00593d80(game+0xe4, 朝向)| > [0x70D89C]`、`[actor+0x6D]==0`、signal 标志位通过，并且按索引从 `+0xB0`/`+0xAC` 取出的 per-approach float **恰为 0.0**，满足才 `add_score(7, empty, 0)`（−10）；尾部调 `FUN_004770c0` 并记录索引/信号对象。
- `0x07` 现场截图（2026-11-14，observed）：schoolbus2 自动演示同一次运行捕获 5 张（`recon/shots-r23c/`，不入库，事件时刻 34.82/44.36/45.15/56.29/67.03 s，`ret=0x00477082`）。34.82 s 的画面为红灯路口，HUD 红脸 + `分数 -010` + 顶部「扣分 -10」，0.9 s 后同一路口触发 `0x0E`（−200），呈「先小罚后大罚」；其余画面出现在公交站/城市街道附近，说明触发对象随车辆当前信号对象而变。`+0xB0/+0xAC` 的物理语义（可能为通行窗口/相位剩余）仍未取证，**不接线**。
- `0x09`：`FUN_004770c0`：先 `ctrl+0x905C -= dt`；玩家信号对象类型 3 且 `vtable+0x48() > 2` 时清零；类型 2 且 `ctrl+0x9050` 索引变化、计时器 `<= 0` 时，取 `+0xB0/+0xAC` 的 per-approach float，`> 0.0` 即 `add_score(9, empty, 0)`（+10），随后 `ctrl+0x905C = ctrl+0x9058`（冷却/节流）并记录索引。与 `0x07` 成对：同一索引变化时 float 为 0 罚 −10、大于 0 奖 +10；float 语义仍未取证，不接线。
- `0x0B`：`FUN_004de880` 乘客上客状态机：`[actor+100] == 0` 且活动控制器 `vtable+0x48()` 返回 false 时发 `add_score(0x0B, empty, 0)`（−5）；其余分支执行上客/下车流程。与玩家驾驶操作无关，本仓不接线。
