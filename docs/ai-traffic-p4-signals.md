# AI 交通 P4：路口红绿灯（prefab 灯数据 → 信号周期 → 灯杆渲染）

2026-10-25。目标：核实原版红绿灯逻辑（prefab 里的灯怎么算），为路口生成灯杆模型并跑红绿灯循环。

## 1. 结论摘要

- **灯数据全在 prefab `.pdd` 里**：每个路口 prefab 有 0–4 条 `light` 记录（位置、朝向、`lightNum`），
  每条**入口车道曲线**带 `lightTime`（相位组 id：0 / 2 / 4）；另有 `/def/world/tr_light.def` 定义灯类型
  （1 种 "Default"、3 个模型、`fall_down`）和 `road.def` 的红/橙/绿颜色材质。
- 原版 exe 有 `traffic_light_timer` / `tr_light_item` / `tr_light_model_t` 三个类负责灯 item 与周期；
  **周期常量已定位**（`.data 0x6FD2AC`：20,2,20 / 20,2,20 / 15,2,18，最自然读法是每组绿 20 s、黄 2 s、
  下一组绿 20/18 s）。全红清空常量与 timer 状态机细节仍未取证，用项目默认 1 s 兜底。
- 已实现（本轮）：真实图 **70 个带灯 prefab placement → 222 个信号路口 + 222 个灯头**；模拟按相位组
  轮转（20 s 绿 / 2 s 黄 / 1 s 全红，Director 可配）；场景里按玩家距离懒生成灯杆 + 红/黄/绿灯头。
- 复用现有语义：图里每个 prefab port 就是一个 sim junction（`(placement, PDD node)`），每个 port 的
  入口 lane 组一致（29/29 个带灯 prefab 校验过），所以现有 `JunctionArbiter` 的"整路口 Stop/Allow"
  正好等于"该相位组红灯"，**模拟核心不需要改**。

## 2. 数据层取证（observed，逐字节）

### 2.1 `.pdd`（Prism Prefab Descriptor）

头部：`u32 magic=0x0F` + 8 个计数（node/curve/un/light/terrain/terVar/un2/endData）+ 9 个偏移；
数组按 **node → curve → light** 顺序连续存放（用 47 个文件核对：`lightOffset = nodeOffset + nodeCount*1376 +
curveCount*116` 成立）。

| 结构 | 大小 | 字段 |
|---|---:|---|
| `PNode` | 1376 B | `terrainPointIndex, terrainPointCount, pos(3f), dir(3f), 1280 B 未知块, inLane[8], outLane[8]` |
| `Curve` | 116 B | `uData0..4, startPos, endPos, startDir, endDir, length, next[4], prve[4], inCount, outCount, **lightTime**` |
| `Light` | 32 B | `pos(3f)` + **yaw-only 四元数 `(w,x,y,z)`**（= `dir.x, dir.y, dir.z, uData0`）+ `lightNum(int)` |

- `inLane` / `outLane` 是**曲线索引数组**（-1 填充），从下标 0 开始；早期用 1300 偏移的解析器把
  "未知块尾部 12 B + 前 20 B" 当成了 inLane，误以为前 3 项是特殊字段——已修正（C# `PddFile` 一直是正确的）。
- **29 / 47 个 prefab 有灯**（2–4 条 Light 记录；`fork/*`、`land*` 无灯）。
- `lightTime ∈ {0, 2, 4}`，是**相位组 id**（规范化为 0/1/2）；同一 prefab 每个 port 的入口 lane 组
  完全一致（29/29 校验），所以一个 port = 一个组 = 一个 sim junction。
- Light 位置在路口角落外约 10–50 m、`y=0.2`（灯杆基座）。
- **`dir` 不是朝向向量**：Light 记录在 `pos(3f)` 之后是一个 **yaw-only 四元数**，按 `(w,x,y,z)` 存储：
  `w=dir.x`、`x=dir.y`（实测恒 0）、`y=dir.z`、`z=uData0`（实测恒 0）。因此 `dir` 的 (x,z) 分量是
  **半角的 cos/sin**（取值为 0 / ±0.7071 / ±1，即 yaw = 0/90/180/270°），不是灯面朝向。
  灯面 = 模型 -Z 绕 `yaw` 旋转，`yaw = 2*atan2(dir.z, dir.x)`；灯面朝向
  `face = (-sin(yaw), 0, -cos(yaw))`。exe 侧证据：`FUN_004bb270` 把 Light 记录的第 4~7 个 float 当四元数
  与 prefab 旋转四元数相乘后传给 `FUN_004d2770`，后者把 7 个 float（pos+quat）写进灯 item（`param_1+0x34..0x4c`）。
- **每盏灯正好对应一个信号 port**：按 `face ≈ -approach` 绑定后，29 个带灯 prefab 的 **93/93 个
  signalised port 都有且仅有一盏灯**（每盏灯 `dot(face,-approach) ≈ 1.00`）；灯全部是**远侧右角
  (far-side right corner)** 信号，符合美式"一进口一灯"布置。
- 早期实现把 `(dir.x, dir.y, dir.z)` 当成朝向向量，导致灯杆相对车道偏转 45–90°（2026-10-25 用户反馈
  "红绿灯没有正对车道"）；按上面的四元数解码后修正，`Direction` 字段现在存的是**解出的灯面朝向**。

### 2.3 灯模型内部结构（实测 city1.pmd，渲染依据）

每个灯模型里灯头是 **on/off 双份 mesh**：

- `on_r0 / on_o0 / on_g0`（红/橙/绿 点亮态）与 `off_r0 / off_o0 / off_g0`（熄灭态）；
- `locator1 / locator2 / locator3`：三个 flare 位置，局部坐标约 `(7.5, 7.5/7.0/6.5, -0.27)`
  （灯头在悬臂末端，灯面朝模型 -Z 一侧）；
- 两个 `vis`/`mesh` 视觉部件 + 上述 6 块灯头 mesh（PMG 共 8 个可见 mesh、3 个 locator）。

**原版就是切换 on/off mesh 的可见性显示红黄绿**，不需要 shader/贴图动画；本实现照做。
`lightNum` 与三个模型（city1/2/3）的差异仍未取证（可能是灯头样式或红/黄/绿状态模型，见 §7）。

### 2.4 定义文件

`/def/world/tr_light.def`：
```
tr_light_count:1
tr_light0: " Default | true | /model/traffic_light/city1.pmd - city2.pmd - city3.pmd"
```
即 3 个属性字段（名字 / fall_down / 模型串）+ 3 个模型；`base/model/traffic_light/city{1,2,3}.pmd|pmg`
的 PMG 各自带 `flare.traffic.red / yellow / green` 三个 locator（灯头位置）。
`road.def` 定义 `tr_light_color0/1/2 = /model/road/trlight_red/orange/green.mat`，
`/material/decal/trlight1.mat`、`trlight3.mat` 是加色贴图材质。

## 3. exe 取证

| 证据 | 内容 |
|---|---|
| RTTI / 类名 | `traffic_light_timer(_u)`、`tr_light_item(_u)`、`tr_light_model_t` |
| 字符串 | `Loading traffic light data ....`、`/def/world/tr_light.def`、`tr_lights`、`tr_light_count`、`tr_light%u`、`does not have 3 attribute fields / 3 models` |
| 加载链 | `FUN_005214b0`（全局数据加载顺序）→ `FUN_0052dd00` 解析 tr_light.def（每个 tr_light 必须 3 属性 + 3 模型） |
| 运行时 | `FUN_004bb270`（prefab item 创建灯 item：读 32 B Light 记录、用 `lightNum` 取 16-bit 掩码里的 4-bit nibble）→ `FUN_004d2770`（构造 tr_light_item：选 3 个模型之一、建模型 + flare billboard、材质 trlight1/trlight3、写灯头颜色 `0xFF7D87D7` 等） |
| 周期常量 | `tr_light_item` 类描述符附近 `.data 0x6FD2AC`：`20,2,20 / 20,2,20 / 15,2,18`，随后 `7.5,0,0 / 12,0,0 / 12,0,0`，再后是 3 个材质路径（trlight1, trlight1, trlight3） |

**推断（inference）**：三组 `(绿, 黄, 下一组绿)` 对应 3 个灯模型/样式；`fall_down` 控制灯杆是否可被撞倒；
`lightNum` 是角/样式编号（观测值 0..3，与四个路口角落对应）。

**未知（unknown，需继续取证）**：timer 的精确状态机与相位偏移；全红清空时长常量；第二组三值
（7.5/12/12）的语义（疑似每样式偏移，暂未使用）；3 个模型的差异（可能是红/黄/绿状态模型或灯头样式）；
原版"灯 → 相位组"的绑定是预烘焙还是运行时几何匹配（本实现用几何匹配近似）。

## 4. 实现

### 4.1 图数据（core，引擎无关）

`TrafficSignalPlan`（每个带灯 prefab placement 一个）：

- `JunctionIds[] / JunctionGroups[]`：该 prefab 每个有入口 lane 的 port（= sim junction id）及其相位组；
- `GroupCount`：组数 1..3；
- `Lights[]`：`TrafficSignalLight { Position(世界), Direction(世界=解出的灯面朝向), Group, StyleIndex }`；
  每盏灯按 `face ≈ -approach` 绑定到唯一 port（93/93 覆盖，无重无漏）。

`TrafficGraphBuilder.BuildSignalPlans`：junction id 复用现有 `(placement, PDD node)` 键；组取
`node.inLane` 曲线的 `lightTime/2`；每个灯头按"朝向与 port 入口方向相反 + 距离近"评分绑定到 port；
结果挂到 `TrafficLaneGraph.SignalPlans`，并在 `TrafficGraphBuildReport` 输出
`signals plans/junctions/lights/maxGroups`。

### 4.2 信号周期（core，引擎无关）

`TrafficSignalController`：

- 相位组按 id 升序轮转：组 0 绿 20 s → 黄 2 s → 全红 1 s → 组 1 绿 …；
- `GroupCount == 1` 的路口**常绿**（没有冲突方向，避免无意义停车）；
- 每 tick 输出每 junction 的 `JunctionSignal{Allow/Stop}`；`GetLightState(plan, light, t)` 给渲染用
  （Red/Yellow/Green，黄灯与全红期间入口为 Stop）；
- 构造后零分配；默认常量 20/2/1 与 Director 的 `SignalGreenSeconds/SignalYellowSeconds/SignalAllRedSeconds`
  可覆盖（测试用短周期）。

### 4.3 接线

`TrafficDirector`：真实图且 `SignalPlans.Length > 0` 时创建控制器 + 渲染器；每 tick `SimTime += dt` →
`controller.Update(SimTime)` → 把 `SignalsArray` 填进 `TrafficTickInput.Signals`（现有 arbiter/决策的
Stop 语义直接生效）。`EnableTrafficSignals=false` 回到旧的"无信号按冲突让行"基线。

### 4.4 灯杆渲染

`TrafficSignalRenderer`：

- 模型：`/model/traffic_light/city1.pmd` 构建一次原型，每根灯杆 `Duplicate`（共享 Mesh）；
- 灯头：在模型实例里找 `on_r*/on_o*/on_g*` 与 `off_r*/off_o*/off_g*` mesh，按相位切换可见性
  （红：on_r + off_o + off_g；黄：off_r + on_o + off_g；绿：off_r + off_o + on_g）；
  若 mod 模型没有 on/off mesh，退回"在 locator1/2/3 挂自发光小球"；
- 朝向：`Direction` 已是解出的灯面朝向（模型 -Z 灯面）→ `yaw = atan2(-Direction.x, -Direction.z)`；
  与 PDD 四元数直接推出的 `yaw = 2*atan2(dir.z, dir.x)` 一致（四元数 z 分量为 0，故两者等价）；
- 性能：`VisibleDistance=260 m` 内才懒创建，超出隐藏（0.5 s 扫描一次）；灯头只在状态变化时写；
  统计 `BuiltLightCount / VisibleLightCount / VisibleLampCount / BuildErrors`。

### 4.5 绿灯为什么也会"停一下"：路口仲裁与同向跟随

信号只决定"这个相位组能不能进路口"；真正放行还要过 `JunctionArbiter` 的冲突/出口空间仲裁。
2026-10-25 用户反馈"亮绿灯的路口 AI 也会停一下再走"，根因不在灯：

- `JunctionConflicts` 的冲突表**对角为真**（movement 与自身冲突），`ConflictsWithHolders` 把
  "同入口 movement 的前车"也当成交叉冲突 → 绿灯放行时后车必须等前车**完全清空整个路口**才拿到
  grant，于是车队在绿灯下变成"停—走—停—走"；
- 真实图 300 车 / 180 s 实测（`BUSDRIVER_BENCH_SIGNALS=1` + `--realmabench`）：冲突拒绝 **42 925 次
  全部是同 movement**（cross-movement=0），平均速度 10.33 m/s、stopped 20.7%。

修复：`JunctionArbiter.ConflictsWithHolders` 忽略**同入口 movement** 的 holder——同向跟随交给
前车/占用（leader/occupancy）与出口空间检查；交叉/合流冲突照旧。修复后同一实测：

| 指标 | 修复前 | 修复后 |
|---|---:|---:|
| 绿灯冲突拒绝 | 42 741 | **0** |
| junction grants（5400 ticks） | 22 548 | **33 263**（+47%） |
| 平均速度 | 10.33 m/s | 10.77 m/s |
| 绿灯停止线等待 | — | 2 765 车-ticks（≈0.17%，主要是出口被下游队列堵住） |
| exit-room 拒绝 | 8 115 | 8 780（"不堵路口"策略，属正确行为） |

回归：`junction-same-movement-follow`（同车道两车跟车过路口：同 movement 拒绝=0、后车最低速
7.8 m/s、两车都通过、零重叠）。黄灯/全红仍按 `JunctionSignalState.Stop` 拦停未进入路口的车
（黄灯=停车语义），所以"绿灯刚亮时刚到线的车"先起步属于正常相位行为。

## 5. 验证

| 门禁 | 结果 |
|---|---|
| `--traffic-graph-tests` | PASS **119 checks**（`realmap/signal-plans`：plans=70 / junctions=222 / lights=222 / maxGroups=3，组号、路口存在性、唯一性、**每 port 一灯（1:1）**、灯组与 port 组一致全部通过；`synthetic/signal-controller-cycle`：相位轮转/黄灯/全红/单组常绿） |
| `--traffic-sim-tests` | PASS **113/113**（含新增 `junction-same-movement-follow`：同向跟随不被同 movement 冲突串行化） |
| `TrafficIntegrationTest`（headless/窗口） | PASS **93 checks**；`signals plans=70 junctions=222 allow=87 stop=135 changingPlans=50`（朝向修正后 2 组计划都能跨相位变色）；`signalRenderer built=8 visible=8 lamps=8 errors=0` |
| 截图（非 headless） | `artifacts/traffic-signals-closeup.png`（相机站在灯面前方：悬臂跨过车道、灯头朝来车、红灯亮）；`artifacts/traffic-signals-overhead.png`（`BUSDRIVER_SIGNAL_CAPTURE_PLAN=near` 俯视路口，检查灯杆相对车道位置） |

## 6. 复现

```powershell
cd D:\Code\Godot\bus-driver
dotnet run --project tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release -- --traffic-graph-tests
dotnet run --project tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release -- --traffic-sim-tests
$G='D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe'
& $G --path . --headless --fixed-fps 60 scenes/dev/TrafficIntegrationTest.tscn
# 截图（去掉 --headless）：
$env:BUSDRIVER_TRAFFIC_CAPTURE_SIGNALS='artifacts/traffic-signals-closeup.png'
& 'D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64.exe' --path . --fixed-fps 60 scenes/dev/TrafficIntegrationTest.tscn
```

## 7. 已知限制 / 下一步

1. **周期常量部分取证**：绿/黄（20/2、15/2）有 exe 常量支撑；全红 1 s 是项目默认，timer 状态机与
   相位偏移未取证。若继续 REA：从 `traffic_light_timer` 的 vtable/更新函数（RTTI 名 `0x69ae00` 附近）
   入手，或追踪 `FUN_004d2770` 写出的 0x6FD2AC 常量消费点。
2. **灯 → port 绑定已由数据决定**：按 `face ≈ -approach` 绑定，29 个 prefab 的 93/93 个 port 一灯一 port，
   不再有对角灯绑错的近似；剩余风险只是 prefab 放置旋转/坡度下的世界坐标精度。
3. **3 个灯模型差异未用**：统一用 city1；若取证出 city1/2/3 = 红/黄/绿状态模型，可改为按状态换模型。
4. **左转相位/行人相位不存在**：数据里只有 0/2/4 三组，没有保护左转或行人灯数据。
5. 灯杆朝向已用截图确认（灯面正对来车方向）；早期把 PDD 的 (x,0,z) 当朝向向量是错的，根因见 §2.1。
