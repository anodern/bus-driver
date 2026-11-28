# 评分系统开发计划（Scoring System Development Plan）

> 状态：**S0 已完成；S1 基本完成（错误站 `0x00`、碰撞 `0x0C`、信号违规 `0x0E`、遵守规则 `0x0F` 已接入；`0x01/0x07/0x09` 已于 2026-11-27 接入运行时触发源（`0x01` 冲站/容量遗留、`0x07/0x09` 信号 approach；触发为项目定义、分值 observed）、`0x03` 撞击累积器已按反汇编接入（标定项目定义）、`0x0B` 等 inference 事件保持中立；`0x15` 停靠精度奖励已按 `FUN_004e2150`/`FUN_004e20f0` 反编译落地（到站触发，项目定义））；S2 部分完成（结算分类明细 + 按原版实机结算截图落地的 5/7 行面板与总分公式；评级仍 unknown）；S3 已完成（旧档兼容与 `time` 语义按实机样本定案，存档格式不扩展）；S4 部分完成（prison 线路可装配、策略端到端验证、`prison1` Godot 端到端自检通过、监狱专属结算行已按反编译证据落地、checkpoint drive-through 到站流程已按 `FUN_004e27f0` 证据接入、监狱偏航 `0x0A` 罚分已按 `FUN_004e35d0` 证据落地（200 m / 10 s，`prison1` 自检总分 2190）；直升机 quest item 数据已装配（拾取玩法未做）等差异未做）；S5 部分完成（事件级对等报告已产出；2026-11-14 起用原版进程内存采样直接读取计分计数器，并进一步用 `add_score` 钩子取得 id 级事件证据（`0x01/0x03/0x05/0x07/0x09/0x0C/0x0D/0x10/0x11/0x12/0x14/0x15/0x16` 实测发出；2026-11-14 返回地址钩子定位 `0x05/0x15/0x16` 发出点 `0x49A0DD`/`0x4E231A`/`0x4E241E`）；逐事件金标比对、`0x0B` 触发语义、监狱 quest 拾取玩法与监狱结算行验证仍缺金标；方法与限制见 `scoring-parity-report.md` §10.5/§10.6）**（2026-11-14 更新）。本文描述评分系统的目标、现状、目标架构与里程碑；文中列出的验收项在真正跑通前不得视为已完成。
> 基线：Godot 4.8 beta1、Godot.NET.Sdk/4.8.0-beta.1、.NET 10、Jolt；遵守根目录 `AGENTS.md`，尤其是「`src/core/` 禁止 `using Godot`」与「逆向取证只写事实/地址/常量，不粘贴原版伪代码」。
> 关联文档：
> - [`docs/scoring-events-exe-recon.md`](./scoring-events-exe-recon.md)：23 个 `add_score` 事件号的原版取证（发出点、条件、比例）。
> - [`docs/busdriver-exe-recon.md`](./busdriver-exe-recon.md) §3.9–3.15：评分容器、里程节拍、事件表、控制器主循环、准点分。
> - [`docs/vehicle-route-driving-design.md`](./vehicle-route-driving-design.md) §7.3/§7.4：首版评分子集与 high-score 持久化。
> - [`docs/parity-checklist.md`](./parity-checklist.md)：M3-09 / M3-11 / M3-12 / M3-13 / M3-23 对等验收项。
> - [`docs/scoring-parity-report.md`](./scoring-parity-report.md)：S5 评分对等报告（23 事件证据等级与实现状态、金标缺口）。

## 1. 开发目标

- **规则对等**：以原版 `busdriver.exe` 取证为准，实现 23 个 `add_score` 事件（`0x00`–`0x16`）的账本与触发语义。每条规则标注 `observed` / `inference` / `unknown` 三级证据；`unknown` 规则保持中立行为，**不得冒充已实现**。
- **可观测**：每次计分产生可查询的事件日志（事件 id、分值、发生时刻、线路策略是否放行），供 HUD、结算与调试消费；日志是排障与对等验收的第一手数据。
- **可测试**：核心账本纯引擎无关（`src/core/game`，禁止 `using Godot`），可通过 Smoke 无头运行；每条规则至少一条断言，不依赖 Godot 场景即可回归。
- **可扩展**：线路类型策略（公交线 `bus_lane_mission_ctrl` / 监狱线 `prison_mission_ctrl`）在账本入口过滤，规则目录与策略解耦，为后续任务类型留扩展点。
- **显示正确**：结算、高分榜、存档统一使用最终分 `FinalScore`（钳制 `[−9999, 100000]`）；质量分百分比只作为结算明细行，不再充当最终分。

## 2. 范围与非目标

**本阶段范围**

- 事件规则目录：`0x00`–`0x16` 的分值、变量分缩放、质量比例、冷却、一次性与条件字段。
- 账本策略：公交线全放行 / 监狱线白名单；冷却与一次性状态；事件日志与累计统计。
- 结算与存档字段：`FinalScore` 贯通 `RouteDebriefing` → UI → 高分榜 → `save/<mission>.sii`。
- HUD 与结算展示：分数行、结算明细分类行、最终分显示修复。
- 无头测试与本文档。

**非目标（本阶段不做）**

- **不伪造 `unknown` 规则**：`0x04` 的发出点、评级阈值语义（原版 `vtable +0x40` 注册的 `{2, 20, 200, 2000}`）、`+0x78` / `+0x8c` 内部量的衰减语义，均不凭猜测补齐。
- 不重做高分榜存储格式：`save/<mission>.sii` 的 `high_score_data_table` + 6 行 `high_score_data` 结构保持现状，只保证写入的是最终分。
- 不完全实现监狱线玩法：S4 只做 `add_score` 白名单策略过滤、`prison1/3/4` 数据装配、乘客数组补 0，以及按反编译证据裁剪监狱结算行（省略乘客行）；乘客/门联锁等玩法差异仍不做（差异未取证）。
- 不改车辆物理、交通 AI 或地图数据格式；事件源接入只新增调用点。

## 3. 现状盘点（S0 前）

### 3.1 已实现（`src/core/game`）

| 能力 | 当前实现 |
|---|---|
| 质量分 | `QualityA` / `QualityB` 各 `0..1`，每秒 `+0.002`（`ScoreLedger.QualityGrowthPerSecond`），夹取 `[0,1]` |
| 显示分 | `DisplayedScore = (QualityA + QualityB) / 2`；`DisplayedScorePercent` 四舍五入为 `0..100` 百分比 |
| 累计统计 | `BonusPoints` / `BonusCount` / `PenaltyPoints` / `PenaltyCount`，罚分按正数累计（`FinalScore` 里做减法） |
| 最终分 | `FinalScore = Clamp(BonusPoints − PenaltyPoints, −9999, 100000)`（原版 `mission_data+0x68`） |
| 里程奖励 | 里程累加超过 `1609.344 m` 后首次授予 `0x14`（`+170`），并置「已授予」；原版维度顺序 `{0x14, 0x13, 0x12, 0x11}` 中取第一个未授予项，当前实现保守地每任务只授一次 |
| 准点分 | `TimeLimitScore(elapsed, time_limit, bonus_time_limit)`：缺参返回 `0`；`elapsed ≥ L+B` 返回 `0`；否则 `q = clamp((elapsed−L)/B, 0, 1)`，结果 `floor(100·(1−q)^1.5 + 0.5)` |
| 事件入口 | `AddEvent(ScoreEvent, int repeat = 1)`：固定分事件按 `switch` 记账 |

### 3.2 已接线（有触发源）的计分事件

| 事件 | 分值 | 触发点 | 备注 |
|---|---|---|---|
| `0x05` 到站 | `+100` | `RouteSession.ArriveAtStop` | 公交线到站计分路径 |
| `0x06` 到站（监狱线） | `+100` | `RouteSession.ArriveAtStop` | 监狱线策略下替代 `0x05` |
| `0x02` 分段晚点 | `−80` | `RouteSession` 分段倒计时归零 | 每段只罚一次 |
| `0x00` 错误停站 | `−100 × 站点计数` | `RouteSession.ArriveAtStop`（非目标站） | S1：`_wrongStopCounts[stopIndex]` 每报一次 +1，同一站升级为 `−200/−300…` |
| `0x0C` 碰撞 | `−100`（质量 `0.2/0.4`） | `RouteDriveController.OnVehicleBodyEntered` → `RouteSession.ReportCollision` | S1：仅 AI 交通层刚体；5 s 锁定；监狱线策略过滤 |
| `0x11`–`0x14` 里程 | `+15/+40/+90/+170` | `ScoreLedger.Tick` 内部里程节拍 | 当前固定授予 `0x14` |

### 3.3 账本已有规则、但**没有触发源**

`0x0E` 交通违规 `−200`（比例 `0.1/0.05`）与 `0x0F` 遵守规则 `+30` 已写入账本；S1（2026-11-12）接入运行时触发源：`TrafficRuleTracker` 从车道图预计算「路口 approach 表」，用玩家车位置/朝向做停止线越线检测，信号相位直接复用 AI 车流同一 `TrafficSignalController.GetGroupState`。`0x01`、`0x04`、`0x07`–`0x0B`、`0x0D`、`0x10` 的触发条件仍是 inference/unknown（`0x03` 已确认为撞击累积器并接入，见下）；`0x15` 已由 `FUN_004e2150`/`FUN_004e20f0` 确认为停靠精度奖励并落地（其中 `0x0D/0x10` 的发出点与 `0x10` 的严重度阈值已定位，玩法接线仍未落地），留给后续 S1 阶段（不得凭猜测接线）。

### 3.4 结算 / 存档 / UI

- `RouteDebriefing` 生成结算明细（S0 为 6 行：乘客 / 任务时间 / 驾驶奖励 / 驾驶惩罚 / 时限奖励 / 分数百分比；2026-11-13 按实机截图改为 5 行：乘客 / 准点率 / 驾驶加分 / 驾驶处罚 / 总分）；电动任务追加 2 行能量明细。
- S2（2026-11-12）：`RouteDebriefing` 新增分类明细字段（`WrongStopCount/Points`、`CollisionCount/Points`、`ViolationCount/Points`、`LateSegmentPoints`、`MileageBonusPoints`），由账本事件累计读回；`DebriefingText.BuildBreakdownLines` 生成 6 行本地化明细（碰撞 / 违规 / 晚点 / 误停 / 里程 / 时限），`ResultView` 在结算正文下方展示（`BreakdownText` / `BreakdownLineCount`），12 语言键 `ui_debrief_breakdown_*` 经 `i18n/_extra` 合并。
- S2（2026-11-13，按原版实机结算截图 m02237/m02238）：结算面板重排为四行双列 + 独立总分框；`RouteDebriefing` 新增 `PassengersPoints` / `PunctualityScore` / `PunctualityPoints` / `TotalScore` / `DrivingBonusCount` / `DrivingPenaltyCount`；`TotalScore = 乘客数×50 + 准点百分比×10 + FinalScore`，结算/榜单/存档改用 `TotalScore`（HUD 运行中仍用 `FinalScore`）；i18n 删除 4 个旧键、新增 `ui_debrief_punctuality` / `ui_debrief_total` 并把乘客/奖励/罚分改为双占位。
- 存档 `save/<mission>.sii` 的 6 槽高分榜已写入 `FinalScore`（`MissionSaveStore.RecordScore` → `HighScoreTable.Insert`）。
- UI 已有 `GameHudView` 分数行（质量百分比 + bonus/penalty）与 `ResultOverlay` 结算面板；结算面板分数行统一使用 `FinalScore`。

### 3.5 缺口（按优先级）

> **S0 完成后状态（2026-11-12）**：缺口 1、2 已关闭（引擎重构 + UI 最终分修复，验收见 §6.1）；缺口 3 已关闭（S1 接入了错误站 `0x00`、碰撞 `0x0C`、信号违规 `0x0E`、遵守规则 `0x0F`，见 §6.2）；缺口 4 由 S2 关闭、缺口 5 由 S5 部分承接。

> **S2 部分完成后状态（2026-11-12）**：缺口 4（结算分类明细）已关闭；评级映射未实现——原版 `{2, 20, 200, 2000}` 的比较语义仍未取证，按非目标约定不伪造，继续挂在 S2 待办。
> **S2 结算面板更新（2026-11-13）**：按用户提供的原版实机结算截图（m02237/m02238）落地四行双列 + 总分面板与 `TotalScore = 乘客×50 + 准点×10 + (奖励−罚分)`；结算/榜单/存档改用总分，HUD 运行中仍显示驾驶分。评级仍 unknown（截图无评级 UI）。

> **S4 部分完成后状态（2026-11-12）**：原「监狱线玩法未装配」缺口已缓解——`prison1/3/4` 三条真实线路可装配，监狱策略在真实线路上端到端断言（`--mission-tests` 201），白名单接受集合由 `ScoringTests` 全事件扫描锁定；`prison1` 的 `RouteDriveTest` 端到端自检已 PASS（13 站服务、最终分 1200、信号事件被白名单拒绝）。监狱线专属结算行已按反编译证据落地（结算面板省略乘客行，`RouteSession`/`DebriefingText` 按控制器类型输出 4/6 行）；checkpoint 到站按 `FUN_004e27f0` 证据改为 drive-through（到达即清点、无停靠/车门/等待），`prison1` 端到端总分 2200（2026-11-14 起 `0x0A` 偏航罚分改用 chase 标记位置作 waypoint，自检传送场景下标记速度衰减、无 −10 触发）；直升机 quest item 等玩法差异仍未实现（差异未取证，见 §6.5）。

1. **账本表达力不足**：只识别 10 个事件 id（`0x02/0x05/0x06/0x0C/0x0E/0x0F/0x11–0x14`），无法表达变量分、冷却、一次性、条件与策略；监狱线过滤未实现。
2. **最终分显示 bug**：`src/ui/Hud/GameHudView.cs:272` 与 `src/ui/Results/ResultView.cs:519`（S0 前位置）用 `Debriefing.DisplayedScore`（`0..1`）取整，界面显示 `0` / `1` 而非 `FinalScore`（例如 `400`）。`RouteDebriefing` 也还没有 `FinalScore` 字段。（S0 已修复）
3. **事件源未接入**：碰撞 / 交通违规 / 遵守规则 / 错误站 / 冲站等事件在 `src/game`、`src/traffic` 层没有调用点。
4. **评级阈值未取证**：原版 `vtable +0x40` → `FUN_004e06e0` 经 `FUN_004e4890` 写入四个整型值 `{2, 20, 200, 2000}`（值对象 `+0x14 = value`、`+0x18 = 0x237`、`+0x19 = 0x23` 标志）。2026-11-12 补证：写入目标是**结算数据单元** `[game+0x37C]+0x34`（名字 `base_mission_ctrl_u`），调用点在结算列表构建函数 `0x4E2EB0` 末尾（该函数写 `@@ui_passengers_transported@@`/`@@ui_mission_time@@`/`@@ui_driving_bonus@@`/`@@ui_driving_penalty@@` 四类行）；仍未发现比较/渲染这四个值的代码，故不构成评级映射证据。结算无评级/分类明细。
5. **对等验收未做**：原版录像/存档黄金对照缺失；`docs/parity-checklist.md` 的 M3-09 / M3-11 / M3-12 / M3-13 / M3-23 均未勾选。

## 4. 证据来源与约定

### 4.1 证据分级

| 级别 | 定义 | 写入代码/文档的要求 |
|---|---|---|
| `observed` | 反汇编指令流、PE 字节、字符串或数据结构直接可见 | 可直接实现；文档标注地址（VA）或字段偏移 |
| `inference` | 由条件、上下文或同类结构推断，未经运行验证 | 实现时保留注释与文档标注；验收时不得宣称「与原版一致」 |
| `unknown` | 未取证 | 保持中立行为或抛出明确不支持；禁止编造规则 |

原始反汇编与证据 JSON 只放 `recon/`（已 gitignore），不入库；本文只写事实、地址与常量。

### 4.2 事件表（`add_score` 派发器 `FUN_004e0b70`，23 项）

分值列为 `observed`（派发器事件表直读）；「情形证据」列指该事件在玩法中的语义映射等级。

| event | 分值 | 附加行为（比例 / 冷却 / 一次性 / 条件） | 原版发出点（VA） | 情形证据 |
|---|---|---|---|---|
| `0x00` | `参数 × −100` | 变量罚分 | `0x49A313`（`FUN_0049a240`） | inference（中） |
| `0x01` | `value × −90` | 每站一次；用后清零该站 `mission_data+0xC8` 元素 | `0x49A3DB`（`FUN_0049a240`） | observed（分值）；2026-11-27 已接线：冲站/容量遗留（项目定义触发） |
| `0x02` | `−80` | 分段倒计时 `+0xE8` 归零时发 | `0x49A415`（`FUN_0049a240`） | inference（中高） |
| `0x03` | `−40` | 撞击累积器：`[damage+0x20] += 平方接触量度 × 全局缩放`，> 0.5 发一次并重置 −10 | `0x4F72FF`（`FUN_004f7290`，由 `FUN_004801e0@0x480765` 调用） | observed（机制）/ 标定项目定义 |
| `0x04` | `+100` | — | **未发现发出点** | unknown |
| `0x05` | `+100` | 格式化为到站文案 `@@ui_great_next_stop_name@@` | `0x49A0DD`（`0x499EC0` 尾段） | inference（中） |
| `0x06` | `+100` | 换站 / 检查点；发前先做站点进度归一化 | `0x4E336E`（`FUN_004e31a0`） | inference（中高） |
| `0x07` | `−10` | 无冷却（2026-11-14 钩子实测两次相隔 0.9 s 均落分；反汇编 `[ctrl+0x6C] < 0` 后置 5.0 的语义仍未解释） | `0x47707C`（`traffic.cpp`） | observed（分值）/ inference（语义）；2026-11-27 已接线：红灯 approach（项目定义触发） |
| `0x08` | `+20` | 同一 actor 只发一次（`actor+0x1A4` 记忆） | `0x4DF2D7`（`game_actor.cpp`） | inference（中） |
| `0x09` | `+10` | 与 `mission_data+0xAC` 的浮点比较成立才发 | `0x477217`（`traffic.cpp`） | inference（低）；2026-11-27 已接线：绿灯 approach（项目定义触发） |
| `0x0A` | `−10` | 监狱控制器每帧 tick（`FUN_004e3e00`）按 200 m 半径 / 10 s 偏航计时发 | `0x4E36F3`（`FUN_004e35d0`） | observed（静态）；已实现（项目定义 waypoint = 到下一 checkpoint 距离） |
| `0x0B` | `−5` | 轻罚；`[actor+0x64] == 0` 且控制器 `vtable +0x48` 返回 false | `0x4DE8F4`（`game_actor.cpp`） | inference（中） |
| `0x0C` | `−100` | 比例 `0.2/0.4`；碰撞后写入 `actor+0x1A8 = −5.0`（5 s 锁定） | `0x4DD43C`（`FUN_004dd050`） | inference（中） |
| `0x0D` | `参数`（变量分） | 比例 `0.3/0.5` | `0x4DF596`（`FUN_004df500`） | unknown（发出点已定位：`FUN_004df500` 按 actor 类型/随机量构造位置后发出） |
| `0x0E` | `−200` | 比例 `0.1/0.05` | `0x4DF1F9`（`FUN_004df050`） | inference（中） |
| `0x0F` | `+30` | 与 `0x0E` 同函数的另一分支 | 同上 | inference（中） |
| `0x10` | `−50 / −100 / −200`（碰撞严重度） | 无质量扣减（2026-11-14 交叉验证） | `0x47422C`（回调 `0x4740F0` 注册于 `[obj+0x64]`） | observed（分值/阈值：20/60 mph → `−100/−200`，否则 `−50`；消息键 `@@ui_vehicle_crash_low/medium/high@@`） |
| `0x11` | `+15` | 里程维度；`{0x14, 0x13, 0x12, 0x11}` 中取第一个未授予项 | 里程节拍 `FUN_004e1f80` | observed（号）/ inference（语义） |
| `0x12` | `+40` | 同上 | `0x4E208E` | 同上 |
| `0x13` | `+90` | 同上 | `0x4E208E` | 同上 |
| `0x14` | `+170` | 同上；当前实现固定首授本项 | `0x4E208E` | 同上 |
| `0x15` | `value`（0–60） | 站台局部系偏移 + 航向差 | `0x4E231A`（`FUN_004e2150`） | observed：停靠精度奖励，三段 falloff 各 20 分（横向 0.25→0.5 m、纵向 1.0→2.5 m、航向 11→23°）；本仓到站触发（项目定义） |
| `0x16` | `0` | 空操作；只用于开门文案 `@@ui_open_door_prefix/suffix@@` | `0x4E241D`（`FUN_004e2340`） | observed（号）/ inference（语义，高） |

### 4.3 比例 / 变量分 / 冷却 / 一次性语义

- **质量比例**：事件命中时把质量分量 `A`、`B` 各减去对应 `ratio` 并 clamp 到 `[0,1]`（原版 `FUN_004e1200` / `FUN_004e1390`；`0x03/0x0C/0x0E/0x0D` 各带两个 ratio（`0x10` 经同进程钩子/计数器交叉验证无质量扣减），分别作用于 `A`、`B`）。`0x0D` 虽是变量加分事件，但同样扣减质量条（`0x10` 不扣减）——这是取证结果，不额外解释为奖励。
- **变量分**：`0x00` 用第三 float 实参 `× −100`；`0x0D` / `0x10` / `0x15` 直接把实参作为分值参与累加，缩放系数 `unknown`，实现时必须把「变量分」与「固定分」区分开，`unknown` 部分不外推。
- **冷却**：目录保留 `CooldownSeconds` 字段，但当前没有任何规则使用它；原 recon 曾记 `0x07` 发后置 `this+0x6C = 5.0`，2026-11-14 `add_score` 钩子却实测两次 `0x07` 仅相隔 0.9 s 均落分，故账本**不再**给 `0x07` 加冷却（该字段语义待查）。`0x0C` 碰撞后的 5 s 锁定是事件源层的 actor 状态（`actor+0x1A8 = −5.0`，S1 接入），账本规则同样不给 `0x0C` 加冷却。
- **每站/一次性**：`0x01` 用后清该站 `mission_data+0xC8[stop]`（每站最多一次，2026-11-14 钩子确认）；`0x08` 以 `actor+0x1A4` 记住已发对象；里程授予后四个维度标志全部置 1（当前实现只授一次）。
- **条件**：`0x02`（`+0xE8 == 0`）、`0x03`（段索引 `≥ 1`）、`0x07`（`+0x6C < 0`）、`0x08`（标志与阈值 `±0.55`）、`0x0B`（`[actor+0x64] == 0` 且 `+0x48` 为 false）等条件都必须在账本或事件源中显式表达，不能靠调用频率模拟。

### 4.4 监狱线策略（`observed`）

第二个控制器（`vtable 0x69D408`，`add_score` 槽指向 `0x4E2FC0`；类名最终确证仍 `unknown`，`+0x30` 槽断言路径字符串为 `.\mission\prison_mission_ctrl.cpp`）的 `add_score` 包装器按 22 字节索引表（`0x4E2FF8`）过滤：

- **只放行** `{0x06, 0x0A, 0x0D, 0x10}` 与 `event_id > 0x15`；
- 其余 `0x00`–`0x15` **直接丢弃**，不进入派发器（不记分、不产生日志中的已接受记录）。

S0 必须把该白名单实现为策略对象，并在日志中记录 `Accepted = false`，便于 S4 实测时对照原版。

## 5. 目标架构

### 5.1 数据流

```text
事件源
 ├─ RouteSession（停靠、时刻表、错误站/冲站）          src/core/game
 ├─ src/game 车辆状态（碰撞、驾驶行为）                 src/game
 └─ src/traffic（信号、车道、交通违规/遵守）            src/traffic
        │  AddEvent(event, value, conditionMet)
        ▼
MissionScoringPolicy（BusLine 全放行 / Prison 白名单）
        ▼
ScoreLedger（ScoreEventCatalog：固定分 / 变量缩放 / 质量比例 / 冷却 / 一次性）
        ▼
累计统计 + ScoreLogEntry 事件日志（事件、分值、时刻、是否放行）
        ▼
RouteDebriefing（FinalScore + 分类明细）──► HUD / 结算 / 存档 / 高分榜
```

### 5.2 分层约束

| 层 | 目录 | 约束 |
|---|---|---|
| 核心规则与账本 | `src/core/game` | 禁止 `using Godot`；可被 `tools/BusDriver.Smoke` 直接链接做无头测试 |
| 事件源 | `src/game`、`src/traffic` | Godot 层，只负责检测与调用 `AddEvent`，不自行算分 |
| UI | `src/ui/Hud`、`src/ui/Results` | 只读 `RouteDebriefing` / 快照，不重复计算分值与百分比 |

### 5.3 目标 API（S0 已定）

| API | 签名 / 字段 | 说明 |
|---|---|---|
| 账本构造 | `ScoreLedger(MissionScoringPolicy policy)` | 默认公交线策略；`RouteSession` 按 `RouteDefinition.ControllerKind` 选择策略 |
| 事件入口 | `AddEvent(ScoreEvent ev, float value, bool conditionMet = true)` | 统一入口；`value` **无**默认值（避免与兼容重载 `AddEvent(ScoreEvent, int)` 产生歧义），变量分取 `value`，条件事件取 `conditionMet`；未经策略放行的事件记入日志但不变更统计 |
| 规则目录 | `ScoreEventCatalog`（`ScoreEventRule`） | 每事件一条规则：`FixedPoints`（变量事件为 `null`）、`VariableScale`、`QualityRatioA/B`、`CooldownSeconds`、`Conditional`、`OncePerMission`、`Evidence` |
| 日志 | `ScoreLogEntry(Event, Points, ElapsedSeconds, Accepted, Reason)` | 只追加、不可变；`Reason` 记录拒绝原因（`policy` / `condition` / `cooldown` / `once`） |
| 最终分 | `FinalScore` | 口径不变：`Clamp(Σ奖励 − Σ罚分, −9999, 100000)`；结算、存档、高分榜统一使用 |
| 结算 | `RouteDebriefing.FinalScore` + 分类明细行 | 新增字段；`DisplayedScore` / `DisplayedScorePercent` 保留为明细 |
| 策略 | `MissionScoringPolicy` | `BusLine` 全放行；`Prison` 放行 `{0x06, 0x0A, 0x0D, 0x10}` 与 `id > 0x15` |

> S0 之前 `AddEvent` 的签名是 `(ScoreEvent, int repeat = 1)`；S0 重构后主入口为 `(ScoreEvent, float value, bool conditionMet = true)`（`value` 无默认、`conditionMet` 默认 `true` 表示无附加条件），并保留 `repeat` 重载兼容既有调用点，`RouteSession` 逐步迁移到新入口。

## 6. 里程碑

| 里程碑 | 主题 | 状态 | 关键产出 |
|---|---|---|---|
| S0 | 规则目录与账本重构、UI 最终分修复 | **已完成**（2026-11-12） | 事件目录、策略、日志、`ScoringTests`、本文档 |
| S1 | 事件源接入 | **基本完成**（2026-11-12：错误站 `0x00`、碰撞 `0x0C`、信号违规 `0x0E`、遵守规则 `0x0F` 已接入；2026-11-14 `add_score` 钩子实测 `0x01/0x03/0x07/0x09` 实际发出；2026-11-27 `0x01/0x07/0x09` 已接线（项目定义触发：冲站/容量遗留 → 0x01，信号 approach 红/绿 → 0x07/0x09）；`0x0B` 保持中立） | 碰撞 / 错误站端到端触发 + 5 s 锁定；路口越线检测 + 场景接线（bus1 `approaches=379`） |
| S2 | 结算与评级 | **部分完成**（2026-11-13：分类明细 + 按实机截图落地的四行双列/总分面板与总分公式；评级仍 unknown） | 分类明细字段、`BuildBreakdownLines`、`TotalScore`、`ResultView` 明细行 |
| S3 | 存档 / 榜单完善 | **已完成**（2026-11-12：旧档变体兼容、`time` 空串按实机样本定案、格式不扩展） | `--save-tests` 94 checks、原版形状文件写入保持旧行 |
| S4 | 监狱线评测 | **部分完成**（2026-11-13：prison1/3/4 装配 + 策略端到端 + `prison1` Godot 端到端自检 PASS + 监狱结算行省略乘客行 + checkpoint drive-through；直升机玩法差异未做） | `RouteAssembler` 支持 prison、稀疏板上客数组补 0、真实数据断言、策略白名单扫描、`RouteDriveTest` 监狱端到端、`DebriefingText` 监狱 4/6 行、checkpoint drive-through |
| S5 | 对等验收 | **部分完成**（2026-11-12：事件级对等报告；金标比对缺原版录像/操作序列） | `docs/scoring-parity-report.md`、23 事件状态表、金标采集计划 |

### 6.1 S0：规则目录与账本重构（已完成，2026-11-12）

**改动点**

- 新增/重构 `src/core/game/ScoreLedger.cs`：23 事件枚举、变量分、质量比例、冷却、一次性、策略过滤、`ScoreLogEntry` 日志与累计统计；`FinalScore` 与 `TimeLimitScore` 口径不变。
- 新增规则目录与策略：`src/core/game/ScoreEvent.cs`（`ScoreEvent` 枚举、`ScoreEventRule`、`ScoreEventCatalog`）与 `src/core/game/MissionScoringPolicy.cs`（`MissionScoringPolicy` 枚举 + `MissionScoringPolicies` 白名单）。
- `RouteSession` / `RouteDebriefing` 接线：按 `ControllerKind` 选策略；`RouteDebriefing` 增加 `FinalScore` 字段（分类明细字段留到 S2）。
- UI 修复：`GameHudView`（`src/ui/Hud/GameHudView.cs:272` 一带）与 `ResultView`（`src/ui/Results/ResultView.cs:519` 一带）改用 `FinalScore`；质量百分比只留在明细行。
- 新增 `tools/BusDriver.Smoke/ScoringTests.cs` 与 `Program.cs` 的 `--scoring-tests` 入口。
- 本文档。

**验收门槛（可执行）**

```powershell
# 1) 构建 0 errors
dotnet build "Bus Driver.csproj"

# 2) 新规则单测（Smoke 无头）
dotnet run --project tools/BusDriver.Smoke -- --scoring-tests
# 断言：输出 "ScoringTests PASS"，exit code 0；覆盖 23 事件分值、质量比例、冷却、一次性、日志、策略

# 3) 回归
dotnet run --project tools/BusDriver.Smoke -- --route-session-tests
# 断言：输出 "RouteSessionTests PASS"，exit code 0

# 4) 结算 / HUD UI 自检
$env:BUSDRIVER_UI_RESULT_SELFTEST=1
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/UiResultPreview.tscn
$env:BUSDRIVER_UI_HUD_SELFTEST=1
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/UiGameHudTest.tscn
```

**断言清单**

- `ScoringTests`：连续 4 次 `0x05` 后 `FinalScore == 400`；碰撞 `0x0C` 后 `FinalScore` 减少 `100` 且 `QualityA/B` 各减 `0.2/0.4`；`Prison` 策略下 `0x05` 被拒（`Accepted=false`）而 `0x06` 通过；`0x16` 不改变任何统计。
- `RouteSessionTests`：既有到站 / 晚点 / 里程断言不回归。
- `UiResultPreview`：结算面板显示的分数等于 `FinalScore`（用 `400` 用例验证，不再出现 `0/1`）；`UiGameHudTest` 分数行同样断言。

**验收结果（2026-11-12，全部实跑）**

| 验收项 | 命令 | 结果 |
|---|---|---|
| 构建 | `dotnet build "Bus Driver.csproj" -v q --nologo` | 0 errors / 481 warnings（基线 480，增量来自前序未提交的交通工作；本次触碰的文件无新警告） |
| 规则单测 | `dotnet run --project tools/BusDriver.Smoke -- --scoring-tests` | `checks=255, failures=0`，`ScoringTests PASS`，exit 0（新增 CLI 退出码 16） |
| 线路会话回归 | `dotnet run --project tools/BusDriver.Smoke -- --route-session-tests` | `checks=89, failures=0`，`RouteSessionTests PASS`，exit 0 |
| 默认 Smoke | `dotnet run --project tools/BusDriver.Smoke` | MissionData 135 / RouteSession 89 / Scoring 255 / SaveData 82 全 PASS，`FsSmokeRunner OK`，exit 0 |
| 结算 UI | `BUSDRIVER_UI_RESULT_SELFTEST=1` + headless `scenes/dev/UiResultPreview.tscn` | `UiResultPreview PASS (75 checks)`，exit 0 |
| HUD UI | `BUSDRIVER_UI_HUD_SELFTEST=1` + headless `scenes/dev/UiGameHudTest.tscn` | `UiGameHudTest PASS (41 checks)`，exit 0 |
| 线路最终分端到端 | `BUSDRIVER_ROUTE_SELFTEST=1` + headless `scenes/dev/RouteDriveTest.tscn` | `RouteDriveTest PASS`，exit 0；新增断言输出 `score display: final score 220 (result='Score: 220', hud=220)` |

> 注：两个 UI 自检依赖英文默认文案，若用户目录 `Documents/Bus Driver/config.cfg` 持久化了 `g_lang "zh_cn"`，断言会因语言不同失败（既有测试脆弱点，非 S0 引入）。跑自检时应隔离配置目录，例如 `BUSDRIVER_CONSOLE_HOME=$(mktemp -d)`。


### 6.2 S1：事件源接入（基本完成，2026-11-12）

**已接入**

- **错误停站 `0x00`**：`RouteSession.ArriveAtStop` 在「不是当前目标站」分支调用 `ReportWrongStop`，按 `_wrongStopCounts[stopIndex]` 递增的每站计数下发变量分（`value = 计数`，`0x00` 规则 `VariableScale = −100`，即同一站第 2 次 `−200`、第 3 次 `−300`；不同站独立计数）。拒绝原因追加「误停罚分 −100」；`RouteSessionEventType.WrongStop` 仍照常抛出，进度不变。监狱线策略下账本过滤 `0x00`，只报事件不扣分。
- **碰撞 `0x0C`**：`VehicleController.ConfigureBody` 打开 `ContactMonitor`（`MaxContactsReported = 4`）；`RouteDriveController.Configure` / `SetVehicleForDebug` 订阅 `BodyEntered`，只统计碰撞层含 `WorldPhysicsLayers.Traffic` 的刚体，用两体相对速度调用 `RouteSession.ReportCollision`。会话侧：`Finished` 拒绝、低于 `MinCollisionImpactSpeedMs = 0.1 m/s` 拒绝、5 s `CollisionLockSeconds` 锁定（对应原版 `[actor+0x1A8] = −5.0`，锁定只由被接受的事件武装）、接受后账本按 `−100` + 质量 `0.2/0.4` 记账并抛 `RouteSessionEventType.Collision`。HUD 通过 `LastMessage` 提示。
- 为兼容既有 `AddEvent(ScoreEvent)` 调用点，变量事件显式传 `float`（`(float)count` / `0f`），避免解析到 `int repeat` 兼容重载。

**已接入（S1 第二轮，2026-11-12）**

- **信号违规 `0x0E` / 遵守规则 `0x0F`**：触发条件由 `FUN_004df050` 反编译核实（actor 从上一信号对象过渡到信号化路口时，比较所经信号组状态与期望状态：`state == 期望*2` 且 `actor+0x28[+0x148] != −1` → `0x0F +30`，否则 `state != 期望*2+1` → `0x0E −200`）。实现分三层：
  - 核心层 `src/core/game/TrafficRuleTracker.cs`（引擎无关）：`TrafficRuleApproachTable.Build(graph)` 单遍遍历车道图，取每条「普通车道 → connector（路口）车道」的最后一个采样为停止线位置/朝向，按 `TrafficSignalPlan.JunctionIds/JunctionGroups` 展开成 approach 表；`TrafficRuleTracker.Observe(position, heading, groupState)` 做 `along`/横向距离/朝向门限的越线检测（默认 30 m 接近半径、8 m 横向容差、0.5 朝向点积、10 m 重新武装距离），越线后消费一次并重新武装，返回 `TrafficRuleOutcome.Obeyed/Violated/None`（绿灯→Obeyed、红灯→Violated、黄灯→None，对应原版 `+1` 过渡槽不发事件）。
  - `TrafficSignalController.GetGroupState(planIndex, group, timeSeconds)`：由 `GroupCount` + 绿/黄/全红时长推出当前相位组的灯色（与 AI 车流同一相位源）。
  - `RouteSession.ReportTrafficRule(outcome)`：接受时 `0x0F` 记 `+30`、`0x0E` 记 `−200`（含质量比例），抛 `TrafficRuleObeyed` / `TrafficRuleViolated` 事件；`Finished`、`None`、监狱线策略拒绝时返回 false。
  - Godot 接线：`RouteDriveTestScene.UpdateTrafficRuleScoring()` 等 `TrafficMapAttachment.Director` 就绪后用 `LaneGraph` 建表（bus1 实测 `approaches=379 plans=70 lanes=5779`），每帧把玩家车 `GlobalPosition` + 车头朝向 + `director.SimTime` 的组状态喂给 tracker，结果交 `Session.ReportTrafficRule` 并打印触发日志；自检 `CheckTrafficRuleWiring()` 断言 tracker 确实从车道图武装。

**保持中立（证据不足，不接线）**

- `0x03` 撞击累积器（2026-11-14）：`FUN_004801e0` 以平方接触量度 × 全局缩放调 `FUN_004f7290`，`[damage+0x20]` 超过 0.5 发 −40 并重置 −10；`RouteSession.ReportImpact` + `RouteDriveController.OnVehicleBodyEntered` 已接线（能量尺度 `speed² × 0.01` 为项目定义标定）。
- `0x01` 冲站、`0x07` 交通灯轻罚、`0x09`、`0x0B` 轻罚：2026-11-14 `add_score` 钩子实测前三者会发出（值/分值见 parity §10.6），但玩法触发条件仍未全部取证，暂不接线；`0x0B` 仍为 inference/unknown。

**验收门槛（可执行）**

```powershell
dotnet build "Bus Driver.csproj"
dotnet run --project tools/BusDriver.Smoke -- --scoring-tests
dotnet run --project tools/BusDriver.Smoke -- --route-session-tests
dotnet run --project tools/BusDriver.Smoke
$env:BUSDRIVER_ROUTE_SELFTEST=1
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/RouteDriveTest.tscn
```

**断言清单**

- `ScoringTests` 新增 `event sources: wrong stop`：首报 `−100` / 同站升级 `−200`（累计 `−300`）/ 换站独立 `−100`（累计 `−400`）/ `FinalScore == −400`；消息含「误停罚分 −100」；进度不变且抛 `WrongStop` 事件；监狱线策略下 `PenaltyPoints == 0` 但仍抛事件。
- `ScoringTests` 新增 `event sources: collision`：阈值下拒绝；首次接受 `−100`、武装 5 s 锁；锁内拒绝且分值不变；4.9 s 仍锁、5.1 s 解锁后再次接受（`−200`）；两次碰撞后质量 `A≈0.61 / B≈0.21`（0.2/0.4 比例 + 5.1 s 的 `+0.002/s` 增长）；`Finished` 后拒绝；监狱线 `−0` 且不武装锁。
- `ScoringTests` 新增 `traffic rule: junction approach detection`：远距/线前静默；绿灯越线→`Obeyed`（junction/plan/group 回传）；越线后消费一次；退到 `−15 m` 重新武装；红灯越线→`Violated`；黄灯→`None`；反向朝向/横向 20 m→`None`；`GetGroupState` 相位（t=0 group0 绿/group1 红、t=21 黄、t=23.5 group1 绿、未知组红）。
- `ScoringTests` 新增 `traffic rule: session wiring`：`0x0F` 加 `+30` 且事件计数 1；`0x0E` 扣 `−200`、质量 `A 0.9 / B 0.95`、事件计数 1；`Finished` 后两种报告均拒；监狱线两种报告均拒、分值为 0、但仍抛事件。
- 场景侧：`RouteDriveTest` 自检打印 `traffic rules: approaches=379 crossings=0`（脚本化自检用瞬移停站，不真正驶过停止线；越线几何由 `ScoringTests` 合成用例覆盖）。
- 既有 `RouteSessionTests`（89 checks）、默认 Smoke、`RouteDriveTest` 最终分 `220` 不回归。

**验收结果（2026-11-12，全部实跑）**

| 验收项 | 命令 | 结果 |
|---|---|---|
| 构建 | `dotnet build "Bus Driver.csproj" -v q --nologo` | 0 errors / 481 warnings |
| 规则单测 | `--scoring-tests` | `checks=344, failures=0`，`ScoringTests PASS`，exit 0（S0 为 255，S1 累计 +89） |
| 线路会话回归 | `--route-session-tests` | `checks=89, failures=0`，`RouteSessionTests PASS`，exit 0 |
| 默认 Smoke | 无参数 | MissionData 201 / RouteSession 89 / Scoring 344 / SaveData 94 全 PASS，`FsSmokeRunner OK`，exit 0 |
| 线路端到端 | `BUSDRIVER_ROUTE_SELFTEST=1` + headless `RouteDriveTest.tscn` | `RouteDriveTest PASS`，exit 0；`score display: final score 220`；`traffic rule scoring armed approaches=379 plans=70 lanes=5779`；`traffic rules: approaches=379 crossings=0` |

> 注：碰撞阈值 `0.1` 取自原版碰撞分支比较的 double 常量（`0x6AB188`，单位未取证）；本项目按 m/s 解释，属于 `inference`，文档不宣称与原版一致。

### 6.3 S2：结算与评级（部分完成，2026-11-13 更新）

**已落地：分类明细**

- `RouteDebriefing` 增加分类字段：`WrongStopCount/Points`、`CollisionCount/Points`、`ViolationCount/Points`、`LateSegmentPoints`、`MileageBonusPoints`；`RouteSession.CreateDebriefing` 从账本每事件累计（`GetEventCount` / `GetEventPoints`）读回，误差为零、不重复计分。
- `DebriefingText.BuildBreakdownLines`（`src/ui/Common`）生成固定 7 行：碰撞 / 违规 / 晚点 / 误停 / 里程 / 时限 / 冲站与容量遗留；分值为带符号文本（`+N` / `-N` / `0`），无时刻表时时限行显示 `n/a`（2026-11-13 起时限行显示准点积分 = 百分比×10）。行数恒为 `DebriefingText.BreakdownLineCount = 7`，布局稳定。
- `ResultView` 在结算正文下方新增 `ResultBreakdown` 标签（`BreakdownText` / `BreakdownLineCount` 自检口），随 `Refresh()` 重建；`ResultOverlay` 预览路径同样生效。
- 12 语言文案：`ui_debrief_breakdown_{collision,violation,late,wrong_stop,mileage,time}` 加入 `i18n/_extra/<locale>.csv`，用 `--ui-i18n-extract` 合并进 `i18n/ui/*.csv`；占位符集合与 en_us 一致。

**已落地：原版结算面板与总分（observed，2026-11-13）**

实机截图（用户提供 m02237/m02238，bus1 线路完成，中文 UI）给出原版结算面板与总分：

- 右侧标题「完成」，四行双列 + 独立总分框：运送乘客 **20 | 1000**、准点率 **97% | 970**、驾驶加分 **7 | 409**（次数 | 分值）、驾驶处罚 **0 | 0**（次数 | 分值）、总分 **2379**。
- 顶栏「总分 0 0 4 0 9」= 409 = 奖励−罚分（运行中只累计驾驶分，乘客/准点分量在结算时并入）。
- 高分榜前两名 `anodern 2420`、`（遮名）2379`，说明榜单/存档存的是总分。
- 公式：`TotalScore = PassengersTransported×50 + PunctualityScore×10 + (BonusPoints − PenaltyPoints)`；2379 = 1000 + 970 + 409 − 0。

据此实现：

- `RouteDebriefing` 新增 `PassengersPoints`、`PunctualityScore`、`PunctualityPoints`、`TotalScore`、`DrivingBonusCount`、`DrivingPenaltyCount`；`RouteSession` 新增常量 `PassengerPointsEach = 50`、`PunctualityPointsPerPercent = 10`，`CreateDebriefing` 计算上述分量与 `TotalScore`，`Lines` 改为 5 条（乘客 / 准点率 / 驾驶加分 / 驾驶处罚 / 总分）。
- `RouteDriveController.TotalScore`、`ResultView`、`GameHudView` 结算快照与 `CompleteMission` 存档分改为 `TotalScore`；HUD 运行中分数仍为 `FinalScore`（对应原版顶栏 409）。
- `DebriefingText`：柴油 5 行 / 电动 7 行（+2 能量），新增键 `ui_debrief_punctuality`、`ui_debrief_total`，乘客/奖励/罚分改为双占位；删除旧键 `ui_debrief_mission_time` / `ui_debrief_score` / `ui_debrief_time_bonus` / `ui_debrief_time_bonus_na`；`--ui-i18n-extract` 重新生成 `i18n/ui/*.csv`。
- 原版结算数据行来源（observed，反编译）仍记录：基类/公交线 `0x49A100` 写乘客（人数, ×50）/用时（`FUN_004e1cd0` 值, ×10）/奖励（分, 次数）/罚分（分, 次数）；监狱线 `0x4E2EB0` 省略乘客行——监狱「无乘客行」差异已于 2026-11-13 落地（Prison 面板 4/6 行）。
- 结果面板排版（移植侧）：左列 5 行 + 7 行明细（`Collisions`/`Traffic violations`/`Late segments`/`Wrong stops`/`Mileage bonus`/`Time limit`/`Skipped stops`，其中时限制行显示准点积分）、右列高分榜；1920×1080（en_us）与 1280×720（zh_cn）截图核对，全部行（含时限制行）可见、无截断（2026-11-13）。

**未实现：评级**

- 原版 `vtable +0x40` → `FUN_004e06e0` 写入的 `{2, 20, 200, 2000}`：已反编译 `FUN_004e06e0`、`FUN_004e4890` 与调用者 `0x4E2EB0`（结算列表构建），确认这四个值被写入结算数据单元（`base_mission_ctrl_u`）并与乘客/用时/奖励/罚分四类行同批生成，但**没有找到与最终分/质量分比较或渲染的代码**（名字指针 `0x69CF88` 只有写入处与哈希初始化处引用，哈希 `0x900290e2` 写入 `[0x70DEEC]` 后无读取者），实机结算截图也没有评级/星级 UI；因此按现有证据把评级视为**非玩家可见**（二进制无渲染点 + 实机面板无评级行），本仓不实现、不显示评级；若后续找到渲染点再补。评级数值语义仍为 unknown（风险 R1），按非目标约定**不伪造**评级映射。2026-11-27：四个 observed 常量已收进 `src/core/game/MissionRating.cs`（`ObservedThresholds = {2,20,200,2000}`，`MappingKnown=false`、`TryEvaluate` 恒返回 unknown），并有 `--scoring-tests` 断言；**不用于 UI、不落盘**，等找到读取结算数据单元的比较/渲染点再接。

**验收结果（2026-11-13，全部实跑）**

| 验收项 | 命令 | 结果 |
|---|---|---|
| 构建 | `dotnet build "Bus Driver.csproj" -v q --nologo` | 0 errors / 481 warnings |
| 规则与明细单测 | `--scoring-tests` | `checks=350, failures=0`，PASS（新增总分公式断言） |
| 线路会话回归 | `--route-session-tests` | `checks=91, failures=0`，PASS |
| 默认 Smoke | 无参数 | MissionData 201 / RouteSession 91 / Scoring 350 / SaveData 94 全 PASS，`FsSmokeRunner OK` |
| 国际化校验 | `--i18n-tests i18n` | `I18nTest PASS (215 checks)` |
| 结算 UI | `BUSDRIVER_UI_RESULT_SELFTEST=1` + headless `UiResultPreview.tscn` | `UiResultPreview PASS (85 checks)`（含准点率行、总分行、冲站行、公式断言） |
| 游戏 HUD | `BUSDRIVER_UI_HUD_SELFTEST=1` + headless `UiGameHudTest.tscn` | `UiGameHudTest PASS (45 checks)`（自检固定 `en_us`，不依赖用户 `g_lang`） |
| 端到端 | `BUSDRIVER_ROUTE_SELFTEST=1` + headless `RouteDriveTest.tscn` | `RouteDriveTest PASS`；`final score 1960 (passengers 1000 + punctuality 740 + driving 220)` |

### 6.4 S3：存档 / 榜单完善（已完成，2026-11-12）

**已落地**

- **`time` 字段语义（按实机样本）**：原版真实存档 `Documents/Bus Driver/save/schoolbus2.sii`（830 B，玩家 `anodern`、最终分 2420）写出的 `time` 是空串 `""`，因此本项目的写入路径继续保持空 `time`（`MissionResultStore.TryRecordRouteResult` 传 `""`）；不自行编造时间编码。读取侧任何非空 `time` 原样保留并在榜单行末显示（`HighScoreBoard.FormatRows` 已有时间列）。
- **落盘字段策略**：原版存档固定只有 `player_name` / `time` / `score` 三个字段，六槽 `high_score_data_table`。本项目**不扩展存档格式**——S2 的结算分类明细（碰撞/违规/晚点/误停/里程/时限）与未来评级只存在于运行时/结算 UI，不落盘，避免写出原版读不懂的字段；旧档只要三字段齐全即可继续读写。
- **旧档兼容（新增 12 项断言）**：`SaveDataTests` 增加原版存档变体解析——CRLF 与 LF 行尾、UTF-8 BOM、表旁出现未知附加 unit（未来版本新增单元）都必须仍解析出六行；`RecordScore` 在真实原版形状的文件上插入新分时，原 `anodern / 2420` 行保持不动、`time` 仍为空，新行同样写空 `time`，六槽容量不变；榜单行能显示非空 `time`（如 `12:34`）。
- **验收**：`--save-tests` → `checks=94, failures=0`（原 82，习惯基线增加 12 项）；`BUSDRIVER_HIGHSCORE_SELFTEST=1` 与 `BUSDRIVER_UI_HIGHSCORE_SELFTEST=1` 既有断言不变、仍 PASS（读侧未改动）。

**未做（有意）**

- 不把结果写入原版 `Documents/Bus Driver/save`；默认存档目录仍为工程内 `save/`（`BUSDRIVER_SAVE_DIR` 可覆盖），待格式完全验证后再谈迁移。
- 不实现评级字段落盘（评级语义本身未取证，见 S2 未完成项）。

### 6.5 S4：监狱线（部分完成，2026-11-13）

**已落地**

- `RouteAssembler.Assemble` 不再拒绝 `prison_mission_ctrl`：`MissionControllerKind.BusLane` 与 `Prison` 都走同一条装配链（catalog → `time_table_name` → `data_table` → `BusStop.stopID` → MBD node），未知控制器类型仍按 `controller_type` 报错。
- `MissionCatalogEntry.IsSupported` 改为两款控制器都支持，监狱线任务可在任务选择/启动链路中选择。
- 全图 3 条监狱线路真实数据装配通过：`prison1` 13 站 / `prison3` 11 站 / `prison4` 8 站，`vehicle.jail1` 车辆与模型解析通过，`driving_times`/`bus_stop_times` 均为 0 → `TimetableAvailable=false`（无分段倒计时，与 `city3r` 同一处理）。
- **数据异常与处理（`inference`，来自 shipped 数据而非反汇编）**：三条监狱线路的 `entering_passengers` 只有 1 项（`prison1=9`、`prison3=12`、`prison4=10`）、`max_leaving_passengers` 0 项，而时刻表声明 13/11/8 站；公交线 39 条均逐站完整。`RouteAssembler.ResolveStopIntArray(..., allowShort: prison)` 对监狱线把缺失的逐站项补 0（不向其他站复制、不猜总量），声明计数仍须与实际条目数一致；公交线保持逐站严格校验。原版 `prison_mission_ctrl` 是独立控制器类（`0x4E27F0`），其乘客/停站语义尚未取证，故按「只补 0」保守处理，待 S5 金标核对。
- 策略端到端实测（`MissionDataTests.RealPrisonRoutes`，每条线路 22 项断言）：`RouteSession.Score.Policy == Prison`；错误站被拒绝且 `PenaltyPoints == 0`（`0x00` 不转发）；到站第 1 站以 `0x06` 计 `+100`、`0x05` 计数为 0；`ReportCollision(5)` 返回 false、罚分 0（`0x0C` 不转发）。
- `ScoringTests` 新增监狱事件扫描：用新账本逐条发送 `0x00`–`0x16`，接受结果必须与 `MissionScoringPolicies.IsPrisonForwarded` 完全一致，且接受集合恰为 `{0x06, 0x0A, 0x0D, 0x10, 0x16}`（`0x16` 属 `>0x15` 转发、空操作 0 分），对应原版 `0x4E2FC0` 的 22 字节索引表。
- **验证**：`--mission-tests` → `checks=201, failures=0`（原 135，新增监狱装配/策略 66 项）；`--scoring-tests` → `checks=303, failures=0`（原 301）。
- **真实监狱线路 Godot 端到端自检（2026-11-12）**：`BUSDRIVER_ROUTE_SELFTEST=1 BUSDRIVER_ROUTE_MISSION=prison1` 跑 `scenes/dev/RouteDriveTest.tscn` → **`RouteDriveTest PASS`，exit 0**；13 站停站服务全部完成、结算最终分 `1200`（2026-11-13 起到站流程改为 checkpoint drive-through；2026-11-14 起 `0x0A` 偏航罚分以 chase 标记为 waypoint，自检传送场景下不触发，总分 `2200`：准点 1000 + 驾驶 1200、乘客 0），`traffic rules: approaches=379 crossings=4`（信号事件在真实线路上确实触发，且监狱策略把 `0x0E/0x0F` 记为 `accepted=False`，与白名单一致）。监狱线路自检只断言停站/事件/结算：能量与 depot 充电证据按控制器跳过（原版监狱控制器无充电循环）；同时修正了「有乘客模型就必须有 crowd」的过严期望——稀疏控制器可以为站点定义乘客模型而没有上客数，crowd 跟随 `PassengerModelPath` 而非计数。

- **checkpoint drive-through（2026-11-13，observed 证据）**：原版监狱控制器把任务数据当 "checkpoints to drive through" 的列表（`FUN_004e27f0`，`ctrl+0x4C`/`0x50`）。`RouteDriveController.UpdatePrisonCheckpoint` 对 Prison 线路在车辆进入 `ArrivalRadius` 时立即 `ArriveAtStop` + `CompleteStop`（记 `0x06` +100），不要求停稳/对准/开门/等待；`RouteDriveTest` 自检对 Prison 走独立的 drive-through 断言（依次清点 checkpoint、每个 +100、`AtStop` 不出现、车门不打开、停站标牌检查跳过），`prison1` 总分 `2200`（2026-11-14 起；`0x0A` 的 waypoint 改为 chase 标记后，自检传送场景不触发罚分）。

- **quest point 数据装配（2026-11-14，observed）**：`FUN_004e27f0` 断言的「helicopter points 的 quest item」在 MBD 中以 `quest_point_item`（origin 0x0D）表示；`RouteAssembler.ResolveQuestPoints` 按 mission name（`prison1/3/4`，大小写不敏感，兼容 `mission.` 前缀）匹配 origin，把 node 索引与 `map.nodes[idx].position` 装入 `RouteDefinition.QuestNodeIndexes`/`QuestPointPositions`（越界节点跳过、不使装配失败）。`--dump-route` 打印数量与坐标；`--mission-tests` 的 `RealPrisonRoutes` 断言三条线路分别为 63/40/133 个节点、索引与坐标成对、坐标有限，`RealAirport1` 断言公交线 0 个。仅装配数据，不实现直升机拾取/checkpoint 专属计分。2026-11-14 进一步反汇编 `FUN_004e3730`/`FUN_004e3e00`：quest 路径是**脚本化 chase 标记**（`ctrl+0x134` 段索引、`ctrl+0x12C` 段内 progress、`ctrl+0x128` 速度、`0x4b78a0` 段长、段长 <0.0005 跳过；推进后经 `0x56F980` 更新 HUD 目标并把位置写入 `ctrl+0xDC..0xE4`），函数内无 `add_score`；`RouteSession.TickPrisonQuestPath` 按同一插值实现，`RouteDriveController` 用标记位置作为 `0x0A` 的 waypoint（不再用到下一 checkpoint 距离的代理）。`RouteDriveTest` 自检对 prison1 断言 63 个点、标记已初始化/坐标有限，公交线断言 0 个。拾取玩法仍未实现。

- **quest 标记可视化（2026-11-14，项目定义）**：原版 HUD 通过 `0x56F980` 指向 chase 标记；本仓在 `RouteDriveController.UpdatePrisonQuestMarkerVisual` 中为 Prison 线路按需创建 `PrisonQuestMarker`（`MeshInstance3D` + `SphereMesh`，半径 1.5 m、unshaded 橙色发光）并每物理帧同步到 `Session.PrisonQuestMarkerPosition`；非 Prison/未初始化时隐藏。`RouteDriveTest` 自检断言 beacon 存在、可见且与标记位置误差 ≤0.05 m。该信标是本地替代（原版为 HUD 箭头纹理），不参与计分。

**已知问题（不影响评分链，记录待后续）**

- `prison1` 的出生位姿由 `RouteAssembler.BuildSpawn`（首站位置 + 首段朝向）推导，jail1 车体在出生点前方约 0.27 m 处与地图静态网格（`StaticBody3D` 名 `mesh`）保持 2 个接触点；脚本化满油门只能前进约 0.27 m。把车辆先放到 1 号站再驱动则正常（0.89→4.13 m/s、约 14 m），说明车辆/动力链本身无问题，属出生点推导与地图几何的兼容性问题，不在评分里程碑内修复。监狱端到端自检因此不做能量/充电断言。

**未完成（留待后续）**

- 监狱线专属结算行：现有 `RouteDebriefing`/`DebriefingText` 直接复用公交线 6 行明细。2026-11-12 补证（observed，`recon/ev-disasm.py`）：结算数据单元 `[game+0x37C]+0x34` 的行由各控制器 `+0x40` 槽写入——基类/公交线 `0x49A100` 写 `@@ui_passengers_transported@@`（人数, 人数×50）、`@@ui_mission_time@@`（`FUN_004e1cd0` 值, 同值×10）、`@@ui_driving_bonus@@`（奖励分, 奖励次数）、`@@ui_driving_penalty@@`（罚分, 罚分次数）；监狱线 `0x4E2EB0` 写同样的后三行但**省略乘客行**，再追加评级四值。即原版监狱结算**比公交线少一行乘客数**。2026-11-13 按该 `observed` 差异落地：`RouteDebriefing.ControllerKind` 记录控制器类型，`RouteSession.CreateDebriefing` 与 `DebriefingText.BuildLines` 对 Prison 省略乘客行（柴油 4 行 / 电动 6 行，`ExpectedLineCount` 同步）；监狱线乘客数实际为 0（玩家从站 0 起步，`Start()` 不上客），总分退化为准点积分 + 驾驶分。文案/单位语义仍按公交线观测值（`inference`），监狱玩法差异（乘客/门联锁）未做。
- 监狱偏航罚分（2026-11-14，observed 静态）：`FUN_004e35d0` 在玩家距 waypoint >200 m 时把计时器 `[ctrl+0x140]` 每帧 `+dt`，`≥0` 即发 `0x0A`（固定 −10）并重置 −10；近距重置计时器并累加 `[ctrl+0x128] += dt×5`（上限 25）。本仓 `RouteSession.TickPrisonOffRoute` 由 `RouteDriveController` 仅对 Prison 每帧调用；waypoint 初版用「到下一 checkpoint 距离」作代理，2026-11-14 改为 `FUN_004e3730` 证据的 chase 标记位置（`TickPrisonQuestPath`）——标记沿 quest 折线按速度推进（±5 m/s、上限 25），玩家偏航时按同一 200 m/10 s 规则计分。`RouteDriveTest` prison1 自检（传送式停靠）下标记速度衰减、`0x0A` 不再触发，总分回到 2200。
- 监狱线玩法语义（`observed`，2026-11-13 反编译 `FUN_004e27f0`）：监狱控制器 `init` 断言需要「helicopter points 的 quest item」（`mission_data+0xA8`）与「checkpoints to drive through 的 time table」（`mission_data+0xA4`），随后按 checkpoint 列表逐点初始化（`ctrl+0x4C` = checkpoint 数、`ctrl+0x50` = 当前 checkpoint 序号、位置取自 node item）。即原版监狱任务是**按顺序穿过 checkpoint 的限时任务**，没有公交线的乘客/停站语义；本仓已按该证据把到站流程改为 checkpoint drive-through（到达即清点，无停靠/车门/等待），但直升机 quest item 的**数据**已装配进 `RouteDefinition.QuestNodeIndexes`/`QuestPointPositions`（MBD `quest_point_item` origin 0x0D，shipped bus1：prison1=63、prison3=40、prison4=133 个节点），拾取玩法与 checkpoint 专属计分（`0x0A/0x0D/0x10` 的真实触发源）仍未实现。
- 监狱线玩法差异（乘客/上下客/停站校验、`0x0A/0x0D/0x10` 的真实触发源）仍未实现；事件源侧只有 `0x06` 到站可触发。
- 真实监狱线路已在 `RouteDriveTest` 场景端到端跑通（`prison1` PASS），但出生位姿顶网格的已知问题未修（见上），M3-21/22/24 的逐项验收（真实玩家驾驶对照原版）仍未勾选。

**验收命令**

```powershell
dotnet run --project tools/BusDriver.Smoke -- --mission-tests
dotnet run --project tools/BusDriver.Smoke -- --scoring-tests
# 端到端（无头）：监狱线路评分链
$env:BUSDRIVER_ROUTE_SELFTEST="1"; $env:BUSDRIVER_ROUTE_MISSION="prison1"
& $Godot --path . --headless --fixed-fps 60 scenes/dev/RouteDriveTest.tscn
```

### 6.6 S5：对等验收（部分完成，2026-11-12；2026-11-14 转为运行时内存采样）

**已落地**

- 新增 [`docs/scoring-parity-report.md`](./scoring-parity-report.md)：23 条事件逐条列出「原版分值 / 证据等级 / Godot 状态 / 说明」，并覆盖质量分比例、最终分钳制、准点分、里程节拍、监狱白名单、结算与存档字段。
- 结论口径：**已实现 6 条**运行时事件（错误站 `0x00`、晚点 `0x02`、到站 `0x05/0x06`、碰撞 `0x0C`、里程 `0x14`，另 `0x16` 为空操作）、**部分实现 16 条**（规则在目录/账本，无触发源）、**未实现 0 条**（无证据者不冒充）。
- 金标盘点：原版实机存档 `schoolbus2.sii` 给出一个真实最终分（`anodern / 2420 / time ""`），但没有对应操作序列，不能与本项目脚本化自检（schoolbus2 220 分）直接比较；报告第 7 节写明差值不可归因、并列出可执行的金标采集计划。
- `docs/parity-checklist.md` M3-13 备注改为引用本报告（仍未勾选）。
- 2026-11-14：新增外部内存探针（`recon/`, 不入库）直接读取原版任务控制器计分计数器，20 Hz 采样公交线自动演示并反推事件分值/质量比例（详见 `scoring-parity-report.md` §10.5）；已实测 `0x02=−80`、`0x0E=−200`（质量 −0.1）、`0x0C=−100`（质量 −0.2）、`0x09=+10` 与目录一致，并发现奖励侧存在非整数 variable 事件。
- 2026-11-14：用真实钩子事件序列（32 条）在 `ScoringTests` 里回放锁定账本输出，并由「两次 `0x07` 相隔 0.9 s」推翻 5 s 冷却假设（目录去掉冷却）；初版回放把 CSV 十进制 `21/22/16` 误读为 `0x21/0x22/0x16`，随后更正为 `0x15/0x16/0x10`（bonus 575 / penalty 3016 / final −2441，`--scoring-tests` 363）。
- 2026-11-14：反编译 `FUN_004e2150`/`FUN_004e20f0` 确认 `0x15` 为**停靠精度奖励**——横向 0.25→0.5 m、纵向 1.0→2.5 m、航向 11→23° 三段 falloff，各 0–20 分，和即 0x15 值；调用者 `FUN_004e1de0` 每帧从时刻表下一站标记取位姿并与玩家对象 7 个 float 比较。本仓在 `RouteSession.ComputeStopPrecisionValue/ReportStopPrecision` 实现同样 falloff，`RouteDriveController` 在到站接受时用停靠位姿触发（项目定义触发，仅公交线），`ScoringTests.StopPrecisionReward` 断言公式边界与会话/监狱行为，`--scoring-tests` 383。
- 2026-11-14：在探针基础上增加 `add_score` 钩子（`recon/retail_score_hook.py`，替换 `0x4E0B75` 入口 5 字节），取得 id 级事件序列：`0x09/0x03/0x07/0x05/0x01/0x02/0x11/0x12/0x14/0x0C/0x0D/0x10/0x15/0x16` 实测发出，`0x16` 为空操作；由 switch 常量确认 `0x00×−100`、`0x01×−90`、`0x02×−80`、`0x03=−40`、`0x14=+170`，据此把 `0x01` 从固定 −90 改为变量 `variableScale −90`（`--scoring-tests` 357）；详见 parity §10.6。
- 2026-11-14：`add_score` 钩子与计数器同进程联合采样（`recon/hook_events3.csv` + `hook_samples3.csv`）交叉验证账本：12 条事件回放的 bonus/penalty 计数与零售累加器逐项一致（406.402→406、−50→50）；该运行唯一罚分 `0x10` −50 未改质量条 → 删除 `0x10` 的 `0.4/0.8` 比例推断（`--scoring-tests` 434）。

**未完成（阻塞点明确）**

- 原版任务录像/操作序列缺失 → 逐事件 id 级比对仍缺（已改用运行时内存采样拿到计数器级证据，见 §10.5；id 级验证仍需调试器/钩子）；M3-09/11/12/13/23 保持 ☐。
- 原版结算界面与评级截图缺失 → 结算行逐字段对照、评级 `{2, 20, 200, 2000}` 语义仍 unknown。

**验收命令**

```powershell
dotnet run --project tools/BusDriver.Smoke -- --scoring-tests
dotnet run --project tools/BusDriver.Smoke -- --route-session-tests
dotnet run --project tools/BusDriver.Smoke -- --mission-tests
dotnet run --project tools/BusDriver.Smoke -- --save-tests
dotnet build "Bus Driver.csproj"
```

## 7. 风险与未决问题

| # | 未决问题 | 影响 | 下一步取证方式 |
|---|---|---|---|
| R1 | 评级阈值 `{2, 20, 200, 2000}` 的入参比较未取证（值已证实写入结算数据单元 `base_mission_ctrl_u`，与乘客/用时/奖励/罚分四类结算行同批生成） | 结算评级无法声称与原版一致；S2 可能只能给 project-defined 映射 | 继续找读取该结算单元的 UI 渲染路径（单位系统查找 API，不能只靠字符串立即数）；`rea decompile` 结算界面绘制函数 + 原版结算截图对照 |
| R2 | `0x04`（`+100`）与 `0x15`（变量）发出点未知 | 两条规则无法接入触发源；文档中保持 `unknown` | 扩大 `+0x60` 虚调用扫描形态（函数指针表转发），`recon/ev-disasm.py scanvcall` + 人工复核 |
| R3 | `0x00/0x01/0x07/0x08/0x09/0x0A/0x0B/0x0D/0x10` 触发条件仅为 inference | 事件源接入（S1）可能接错玩法情形 | 逐站点的录像对照 + `rea decompile` 调用者函数；确认后把置信度写回事件表 |
| R4 | `FUN_00482610(mission_data, 分值, kind)` 的 `kind` 0/1/2 语义未知 | 奖励/罚分写入不同累加器的规则可能错 | `rea decompile 0x482610`；对照 `this+0x44/0x48/0x5c/0x60` 累加路径 |
| R5 | `1609.344` 的物理单位（英里当量？）与 `mission_data+0x160` 字段名未定 | 里程节拍频率与原版可能不同 | 录像中统计里程与得分节拍；`rea decompile` 写入 `+0x160` 的调用点 |
| R6 | `+0x78` / `+0x8c` 内部量的衰减语义未取证 | 质量分长期行为可能与原版偏差 | `recon/ev-disasm.py` 反汇编相关函数；录像长时间对照质量条 |
| R7 | `_rand()` 取 ≤ `0.66` 阈值的分支语义未知（低分额外惩罚/提示） | 低质量时的隐藏扣分可能缺失 | 反汇编 `FUN_004ded70`；录像中低分场景对照 |
| R8 | ~~监狱线玩法未装配~~ **已缓解（S4 部分完成）**：prison1/3/4 数据装配已通，白名单策略有真实线路端到端断言；监狱线专属玩法/结算差异仍未实现 | 白名单行为已可端到端验证；乘客与停站语义仍可能偏差 | 新增：乘客数组补 0 属 shipped 数据 inference，需原版录像对照监狱任务上下客；`rea decompile 0x4E27F0` 及其调用链确认乘客/停站读取方式 |
| R9 | `0x03` 的「段索引 `≥ 1`」与 `0x0C` 的 `0.1` 阈值比较对象未定位到结构字段 | 条件事件可能误触发或漏触发 | 分段反汇编 `FUN_004f7290` / `FUN_004dd050`；确认字段偏移后写入文档 |

## 8. 变更记录

| 日期 | 里程碑 | 变更 |
|---|---|---|
| 2026-11-12 | S0 | 计划立项：记录 23 事件表、现状缺口、目标架构、S0–S5 里程碑与验收门槛 |
| 2026-11-12 | S1/S2/S4 | S1 错误站 `0x00`/碰撞 `0x0C` 事件源接入；S2 结算分类明细 + 12 语言；S4 `prison1/3/4` 装配、稀疏乘客数组补 0、监狱策略真实线路端到端与白名单扫描；`--mission-tests` 201、`--scoring-tests` 303 |
| 2026-11-13 | S2 | 按原版实机结算截图（m02237/m02238）重排结算面板为四行双列 + 总分，落地 `TotalScore = 乘客×50 + 准点×10 + (奖励−罚分)` 并把存档/榜单/结算覆盖层改用总分；i18n 键调整（5/7 行，12 语言）；`--scoring-tests` 350、`--route-session-tests` 91、`--i18n-tests` 215、`UiResultPreview` 84、`RouteDriveTest` 总分 1960 |
| 2026-11-12 | S3 | 存档/榜单完善：实机存档 `time: ""` 定案、存档格式不扩展、LF/BOM/未知 unit 旧档变体兼容、写入保持原版行；`--save-tests` 94 |
| 2026-11-12 | S5 | 新增 `docs/scoring-parity-report.md`：23 事件逐条证据等级与实现状态、质量/准点/里程/白名单/存档对照、金标缺口与采集计划；parity M3-13 引用报告 |
| 2026-11-12 | S1（第二轮） | 信号事件 `0x0E`/`0x0F` 接线：`TrafficRuleTracker` + `TrafficSignalController.GetGroupState` + `RouteSession.ReportTrafficRule` + `RouteDriveTestScene` 车道图建表；ScoringTests 303→344；`RouteDriveTest` 自检打印 `approaches=379 plans=70` |
| 2026-11-12 | S4（端到端） | `prison1` 在 `RouteDriveTest` 端到端自检通过（13 站服务、最终分 1200、`approaches=379 crossings=4`、监狱策略拒绝 `0x0E/0x0F`）；稀疏 crowd 期望修正；监狱能量/depot 断言按控制器跳过；记录出生位姿顶网格已知问题 |
| 2026-11-13 | S4（结算行） | 按 `0x4E2EB0` 反编译观察裁剪监狱结算面板：Prison 省略乘客行（4/6 行），`prison1` 端到端总分 2200（乘客 0 + 准点 1000 + 驾驶 1200）；`--mission-tests` 216、`--scoring-tests` 354、`UiResultPreview` 84 |
| 2026-11-13 | S5（样本钉定） | 把实机结算面板算术钉成可执行断言：`RouteSession.ComputeTotalScore(20, 97, 409) == 2379`、`(0, 100, 1200) == 2200`（`--scoring-tests` 354→358）；补 `0x09`/`0x0A` 反汇编条件（`FUN_004770c0@0x477217`、`FUN_004e35d0@0x4E36F3`），语义仍 inference、不接线 |
| 2026-11-13 | S4（checkpoint） | 按 `FUN_004e27f0` 证据把监狱到站改为 checkpoint drive-through（`RouteDriveController.UpdatePrisonCheckpoint`：进入半径即清点，无停靠/车门/等待）；`RouteDriveTest` 监狱自检改为 checkpoint 断言（依次清点、每个 +100、无 `AtStop`、车门不动），`prison1` PASS 总分 2200；`--mission-tests` 216、`--scoring-tests` 354 |
| 2026-11-13 | S1/S4（证据复核） | `FUN_0049a240` 反编译确认 `0x00/0x01/0x02` 在正常停站处理路径发出（0x00 值 = `f[ctrl+0x7C]`，下一站被 `min(全局, bus_line_data+0x198)` 重置），本仓「误停 → 0x00」标注为项目定义映射；`FUN_004e27f0` 确认监狱任务是 checkpoint 列表 + 直升机 quest item；0x0B 发出条件按本地反汇编复核 |
| 2026-11-14 | S1（0x10 崩溃严重度） | 本地反汇编确认 `0x10` 是碰撞严重度回调：两对象位置差长度按 20/60 mph 映射 `−50/−100/−200`，带崩溃消息键；`0x0D` 发出点 `FUN_004df500` 定位（actor 类型/随机量 + 位置结构），玩法语义仍未定 → 仅记录证据、不接线 |
| 2026-11-14 | S4（quest handler） | 反汇编 `FUN_004e3730`/`FUN_004e3e00`：quest 路径为脚本化 chase 标记（`ctrl+0x134`/`ctrl+0x12C`/`ctrl+0x128`/`0x4b78a0` 插值、`0x56F980` 更新 HUD 目标），无 `add_score`；`RouteDriveTest` 自检断言 prison1=63 个 quest 点、schoolbus2=0 个；拾取玩法不实现 |
| 2026-11-14 | S4（quest 数据） | `RouteAssembler.ResolveQuestPoints` 装配 MBD `quest_point_item`（origin 0x0D）按 mission name 匹配的节点路径：prison1=63、prison3=40、prison4=133；`--dump-route` 输出 quest 点、`--mission-tests` 226（+10 项）；拾取玩法未实现 |
| 2026-11-14 | S1（0x01 修正） | `FUN_0049a240@0x49A34D` 反汇编确认 `0x01` 读 `mission_data+0xC8[currentStop]` 后清零该站元素、位于正常停站路径 → 每站最多一次；`ScoreEventCatalog` 的 `MissedCheckpoint` 去掉 `OncePerMission`，`ScoringTests` 改为两次都接受（罚分 180）；同时补 `0x03`（`FUN_004f7290` 0.5 s 累加/重置 −10）证据；`--scoring-tests` 358 |
| 2026-11-14 | S1（0x7C 量化） | `FUN_0049a240` 的 `0x00` 值来源 `f[ctrl+0x7C]` 定位到写/衰减点：每站推进由 `min(mission_data+0xD8[nextStop], bus_line_data+0x198)` 赋值（`0x49A53B`–`0x49A565`，共用访问器 `0x460F30`），每帧按 `[ctrl+0x8C]×dt` 衰减（`0x49AA24`–`0x49AA5B`）；确认它是每段浮点质量缓冲而非误停计数，本仓映射继续标注项目定义；`0xC8` 写入点仍未定位 |
| 2026-11-14 | S5（`add_score` 钩子） | 进程内钩子取得 id 级事件（0x01/0x02/0x03/0x05/0x07/0x09/0x0C/0x0D/0x10/0x11/0x12/0x14/0x15/0x16 实测、0x16 空操作）；switch 常量确认 `0x01 = 值×−90` 等缩放，Catalog 把 `0x01` 改为变量并升级 `0x03/0x07/0x0D/0x15` 证据；parity §10.6 |
| 2026-11-14 | S5（返回地址钩子） | 环条目扩到 20 B 记录 `ret`，定位 `0x05`（`0x49A0DD`，`FUN_00499c70` vtable+0x30）、`0x15`（`0x4E231A`，`FUN_004e2150`，值=两浮点之和）、`0x16`（`0x4E241E`，`FUN_004e2340` 开门提示）；更正 CSV 十进制误读（21/22/16 → 0x15/0x16/0x10），回放断言 bonus 575 / penalty 3016 / final −2441（`--scoring-tests` 363）；parity §10.6 |
| 2026-11-14 | S5（运行时采样） | 外部内存探针读取原版控制器计数器（`ctrl+0x44/0x48/0x5C/0x60` 等）并反推事件：实测 `0x02 −80`、`0x0E −200`（质量 −0.1）、`0x0C −100`（质量 −0.2）、`0x09 +10`；奖励侧存在非整数 variable 事件；`ScoreEventCatalog` 的 `0x02/0x09/0x0C/0x10` 证据等级改为 observed；方法/限制见 parity §10.5 |
| 2026-11-14 | S4（quest 标记可视化） | 为 Prison 线路新增 `PrisonQuestMarker` 球体信标跟随 chase 标记位置（`RouteDriveController.UpdatePrisonQuestMarkerVisual`），`RouteDriveTest` 断言 beacon 可见且与标记位置一致；替代原版 `0x56F980` HUD 指向，不参与计分 |
| 2026-11-14 | S4（0x0A 偏航） | 按 `FUN_004e35d0` 静态证据实现监狱偏航罚分：距 waypoint >200 m 计时 10 s 发 `0x0A`（−10）、近距重置并累加；`RouteSession.TickPrisonOffRoute` + `RouteDriveController.UpdatePrisonCheckpoint` 接入，`prison1` 自检 1 次 −10、总分 2190，`--scoring-tests` 392→434；同日按 `FUN_004e3730` 反编译把 0x0A waypoint 改为 chase 标记（`RouteSession.TickPrisonQuestPath`，速度 ±5 m/s、上限 25），自检总分 2200、`--scoring-tests` 449 |
| 2026-11-14 | S1（0x07/0x09 现场证据） | 反编译复核 `FUN_00476d10`/`FUN_004770c0`：`0x07` 用 `ctrl+0x904C/0x9054` 去重、`actor+0x28` 的 `+0xB0/+0xAC` per-approach float 必须为 0、`|FUN_00593d80|` 距离门限；`0x09` 用 `ctrl+0x905C` 倒计时（重置 `+0x9058`）、float > 0 发 +10。原版 schoolbus2 自动演示 5 张 0x07 现场截图（事件时刻 34.82/44.36/45.15/56.29/67.03 s）：红灯路口画面 HUD 显示「扣分 -10」，0.9 s 后触发 0x0E（−200）；触发条件仍未取证，保持不接线 |
| 2026-11-14 | S1（撞击累积 0x03） | 反编译 `FUN_004f7290`/`FUN_004801e0` 确认 `0x03` 为撞击累积器（平方接触量度累加、超 0.5 发 −40 并重置 −10，非周期计时器）；`RouteSession.ReportImpact` + 场景碰撞接线，能量尺度 `speed² × 0.01` 为项目定义标定；`--scoring-tests` 449→463 |
| 2026-11-26 | S1（复核） | 复核 AI 交通 → 任务评分链路：`RouteDriveController.OnVehicleBodyEntered` 的 `0x0C`、`RouteDriveTestScene` 的 `0x0E/0x0F`（`approaches=379 plans=70`）均在位；V5 新增 11 个 `ui_hud_*` 键补进 12 语言与 `i18n/_extra`，`--i18n-tests` PASS (215)、0 缺键；HUD/Result 自检固定 `en_us`，在用户 `g_lang=zh_cn` 下 `UiGameHudTest PASS (45)`、`UiResultPreview PASS (84)`；`Roadmap/AGENTS/parity` 文档已同步 |
| 2026-11-27 | S1/S2（玩法收口） | 接入 `0x01`（冲站/容量遗留，`RouteSession.ReportStopSkipped`/`ApplyLeftBehindPassengers`）、`0x07/0x09`（`TrafficLightApproachTracker` + 场景 delta）、6 秒到站演出（observed `ctrl+0x90=6.0`）与按站 `sun_idx/sky_idx` 切换；结算明细新增第 7 行 `ui_debrief_breakdown_skipped`（12 语言）；评级四常量收进 `MissionRating`（映射仍 unknown）；`--route-session-tests` 148、`--scoring-tests` 477、`--mission-tests` 226、`--save-tests` 94、`--i18n-tests` 215、`UiResultPreview` 85 全 PASS；`RouteDriveTest` schoolbus2 PASS、long1（`BUSDRIVER_TRAFFIC=0`）PASS 并实测 stop#2 sun/sky=8 |
