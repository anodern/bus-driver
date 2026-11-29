# 后视镜（M2-23）：原版依据、实现与验证

> 范围：`src/vehicle/camera/VehicleMirrorRig.cs`、`src/vehicle/camera/dev/MirrorPerfProbe.cs`，
> 以及 MapDrive / RouteDrive / Ets2CoachDrive 三个驾驶场景的挂载点。
> 结论先说：**HUD PIP 的位置/尺寸来自原版数据；相机位姿、FOV 与水平翻转是近似**（原版参数未随包发布）。

## 1. 原版依据

### 1.1 数据（可确认）

`base/ui/ghud.sii` 有两个 `ui_pip`，都带 `mirror: true`：

| 单元 | 行 | 名称 | `coords_l..r` | `coords_t..b` | 尺寸（1024×768 基准） |
|------|----|------|---------------|---------------|----------------------|
| `_nameless.1CBF.3D70` | 4700 | `PIP-left` | 9..181 | 633..303 | 172×330 |
| `_nameless.1CBF.48A0` | 4816 | `PIP-right` | 843..1015 | 633..303 | 172×330 |

外框为 `ui::group`（`PIP-left` `_nameless.1CBF.3B50` 0..188 / 640..296；`PIP-right`
`_nameless.1CBF.4650` 836..1024 / 640..296，188×344），内缩 10 px 的 `frame_common`
（10..180 / 632..304），边框用 `corner.mat` + `white.mat`。左右两块的 x 位置关于 1024 对称
（距边缘 9 px），y 都在 303..633。

### 1.2 exe 字符串（可确认存在，但无参数）

- `driveable_vehicle_data` 字段表含 `interior_mirror_right` / `interior_mirror_left`。
- 相机类 `mirror_camera` / `mirror_camera_u`。
- 输入绑定：`minus` → `mirror_left`，`equal` → `mirror_right`；另有 `hud_mirror` 动作。
- `ui_pip` / `ui_pip_u`、`mirror` 字段名在字符串表里（与 ghud.sii 对应）。

### 1.3 缺口（决定“近似”）

- `base/def/camera/` 只有 `actor_behind_camera`：front / behind / door / driver / start / up
  （10 种车型各一组），**没有** mirror 相机单元。
- 19 台可驾驶车的 `base/vehicle/driveable/*.sii` 都**没有** `interior_mirror_left/right` 值。
- 只有 XML6125 有镜面材质 `vehicle/driveable/XML6125/mirror.dif_spec.add.env.mat`（静态环境
  反射面），其余车型连镜面网格都没有；无逐车型镜面几何可挂平面反射。

因此：PIP 矩形/层级/开关语义按原版；**相机位置、朝向、FOV、是否水平翻转**没有原版数值，
按下述近似实现，代码注释统一标 `APPROX`。

## 2. 实现

### 2.1 为什么用 SubViewport 而不是镜面材质

原版 HUD 本身就有专用的 2D PIP 面板；镜面材质方案需要逐车型识别镜面网格（只有 1/19 车型有），
还要写平面反射投影 shader，风险与工作量都更高。当前实现：每侧一个 `SubViewport` + `Camera3D`
（共享主 `World3D`，`OwnWorld3D=false`），渲染到 `TextureRect`，叠在 HUD 的 PIP 矩形上。

### 2.2 近似参数（`APPROX`）

| 项 | 取值 | 说明 |
|----|------|------|
| 侧向位置 | 车体 AABB 半宽 + 0.42 m | 从 `VehicleCameraBounds.TryGetLocalBounds` 取 AABB，**不写死车宽** |
| 高度 | AABB 底部 + 62% 车高 | 典型客车 ≈ 2.4–2.9 m |
| 纵向 | 车头面 - max(6% 车长, 0.4 m) | 前角后侧 |
| 朝外偏航 | 16° | 直朝后会被车身玻璃填满，真实后视镜看到的是后方外侧车道 |
| 俯角 | 8° | |
| 垂直 FOV | 55°（`KeepAspect=Height`） | 面板 172:330 很窄，水平 FOV ≈ 30° |
| 远裁剪 | 300 m（`Camera3D.Far`） | 镜面不需要 2 km 视距；把远景植被/天际线排除在额外两趟渲染之外 |
| 水平翻转 | 开（`TextureRect.FlipH`） | **近似**：ghud 只说 `mirror: true`，翻转规则未取证；翻转后读起来像真实后视镜 |
| 镜内 Environment | 每相机独立瘦身环境（`Camera3D.Environment`） | 关 SDFGI/SSAO/SSIL/SSR/glow/体积雾/DOF；共享主 `Sky`，仅保留颜色环境光。见 §2.7 |

### 2.3 布局与自适应

设计基准 1024×768，使用**单一均匀缩放**
`scale = min(viewportW / 1024, viewportH / 768)`：

- 左块 `x = 9·scale`，右块 `x = viewportW - 181·scale`（距右边缘 9·scale）；
- 顶部 `y = 156·scale`（2026-11-29 批准上移，原版 ghud 为 303·scale，见 §2.3.1），面板
  `172·scale × 330·scale`，保持 172:330 比例，不随宽高比拉伸；
- `SubViewport.Size` 按质量档缩放：`Full`/`Alternate` 等于面板像素（1:1），`HalfRes` 为一半后由
  `TextureRect` 上采样。

实测：1920×1080 → scale 1.40625，面板 241×464（像素取整），x≈13 / 1666，y 219..683；2560×1440 →
scale 1.875，面板 322×618，x≈17 / 2221，y 293..911。（headless 下窗口尺寸异常时回退到项目设计分辨率
1920×1080，S9 实测 241×464。）面板比例始终 172:330，不随宽高比拉伸；`SubViewport.Size` 按当前质量档
缩放（见 §2.5）。

### 2.3.1 PIP 上移（2026-11-29 批准）

ghud 原始左 PIP 为 x 9..181 / y 303..633（1024×768），但本项目新增的 V5 角落仪表（320×372，顶边
684@1080p）与路线顾问（300×336，顶边 720）会压住两块 PIP 的下半部分（左 ≈188×174 px，右 ≈230×170）。
批准方案：**只把 y 锚点从 303 上移到 156**，x、宽高、172:330 比例、层号 8 全部不动；1080p 落到
y 219..683，1440p 落到 293..911，底边正好清开两个新 HUD（684 / 720）。与原版的偏差只有 y（记录在
§4），这是新增 HUD 与原版 PIP 布局冲突时的取舍：保原版镜面尺寸与水平内缩，让新增 UI 的让位由 PIP
上移承担。

### 2.4 层级与遮挡

- 镜面 HUD 在 `CanvasLayer.Layer = 8`：低于 V5 角落仪表（`VehicleInfoCard` = 9）、游戏 HUD
  （`GameHudView` = 10）、控制台（100）、暂停（130）、结算（140）、高分榜（150）。
- 隐藏时同时把两个 `SubViewport.RenderTargetUpdateMode` 置 `Disabled`（不是只 `Visible=false`），
  暂停/结算/菜单期间**不产生渲染**：
  - 暂停：`PauseMenuOverlay` 设 `SceneTree.Paused`，rig `ProcessMode=Always` 检测后隐藏；
  - 结算/高分榜：`RouteDriveTestScene.UpdateMirrorSuppression()` 在 `_controller.Finished` 或
    停车/过场相机接管时置 `Suppressed`；
  - 主菜单/UI 场景不创建 rig。
- 开关与可见性（2026-11-29）：`g_show_mirrors` 是**会话级 cvar**（默认 0，不读旧配置、不写盘；
  F9 只改内存，见 §2.8），语义是 F9 持久覆盖；优先级为 **F9 覆盖 > 转向灯/双闪 > 关闭**，不再有
  第二个互相打架的开关：
  - F9 覆盖 ON → 两镜常显；
  - 左/右转向灯 → 只开 HUD 对应侧，单侧每帧渲染（不与空侧交替）；
  - 双闪 → 两镜都开；
  - 其余（默认）→ 两镜隐藏，两个 `SubViewport` 都 `Disabled`，零渲染成本。
  订阅 `ConsoleCvarStore.Changed`，与 `g_show_map` 同一套路；控制台打开时 F9 不生效
  （`ConsoleInputLock`）。

### 2.5 成本阶梯（实测超预算后的降级）

2026-11-29 镜内 Environment 瘦身后，1080p 实测（`BUSDRIVER_MIRROR_PERF=1`，vsync off、解除项目
`max_fps=60`；mirrors-off 基线 180 帧 + 每个质量档 180 帧，见 §3.2）：

| `MirrorQuality` | 行为 | 1080p Δmean（静止 / 行驶） |
|---|---|---|
| `Full` | 两块每帧 1:1 渲染 | 0.29 / 0.42 ms |
| `HalfRes` | 两块每帧半分辨率（1/4 像素），纹理上采样 | 0.26 / 0.25 ms |
| `Alternate`（默认） | 每帧只更新一侧，各 30 Hz | 0.16 / 0.23 ms |
| `Off` | 不显示、不渲染（默认状态，F9/转向灯按需打开） | 0 ms |

瘦身后 Full 也在 1 ms 预算内，但默认仍保留 `Alternate`（更省，且开启时左右镜 30 Hz 足够）；
`rig.Quality` 可运行时切换。`BUSDRIVER_MIRROR_LEGACY_ENV=1` 可退回共用主环境做 A/B 对照。

### 2.6 与 `VehicleMultiViewCamera` 的关系

完全解耦：rig 自建 `Camera3D` 放在自己的 `SubViewport` 里，不设主视口 `Current`、不改主相机
位姿；只读取 `Target.GlobalTransform` 与车体 AABB。换车时场景把 `Target` 重绑（MapDrive /
RouteDrive 的 `vehicle` 控制台换车路径已接）。

### 2.7 镜内 Environment 瘦身（2026-11-29）

`SubViewport` 共享主 `World3D` 时，主 `WorldEnvironment` 的 SDFGI/SSAO/SSIL/SSR/glow/体积雾/DOF
会在每个 241×464 的小窗里再算一遍，是卡顿主因。现在每台镜面相机通过 `Camera3D.Environment` 指向
同一个专用 `Godot.Environment`（`VehicleMirrorRig.CreateMirrorEnvironment`）：

- 背景：`BGMode.Sky` 并复用主 `World3D` 的 `Sky`（radiance 缓存，不额外重算）；无天空的 dev 场景
  回退为纯色天空蓝。
- 关闭：`SdfgiEnabled`、`SsaoEnabled`、`SsilEnabled`、`SsrEnabled`、`GlowEnabled`、`FogEnabled`、
  `VolumetricFogEnabled`；`ReflectedLightSource = Disabled`（不做实时反射）。
- 保留：颜色环境光（`AmbientSource.Color`，能量 0.55）、Filmic tonemap、`Camera3D.Far = 300 m`
  （镜子看不到 2 km 外的植被）；单一方向光阴影仍由共享世界提供。
- 主视图的 `WorldEnvironment` 与画质设置完全不动，影响仅限两块镜面。

A/B：`BUSDRIVER_MIRROR_LEGACY_ENV=1` 让镜面退回共用主环境（仅 perf 探针对照用）。1080p 行驶实测
`Full` 1.50 → **0.42 ms**、`Alternate` 0.72 → **0.23 ms**（§3.2），用户体感的镜面卡顿随之消失；
默认关闭时两块 viewport 均为 `Disabled`，成本为 0。

### 2.8 F9 会话内与配置迁移（2026-11-29）

用户反馈“升级后后视镜仍默认开启”。根因不是默认值，而是旧版 `ToggleVisible()` 把 F9 状态写进
`g_show_mirrors` 并标脏，退出时落盘成 `uset g_show_mirrors "1"`；下次启动经 `base/autoexec.cfg`
的 `exec /home/config.cfg` 回放后又把它打回开启。修复：

- **F9 只改内存**：`VehicleMirrorRig.ToggleVisible()` 只翻转 `_cvarVisible`，不写 cvar、不
  `MarkDirty`，退出不会因 F9 落盘。
- **`g_show_mirrors` 是会话级 cvar**：`ConsoleCvarDefaults` 里不带 `Saved` 标志（`src/core/console/ConsoleCvarDefaults.cs:56`）；
  `ConsoleConfigFile.Load` 只恢复带 `Saved` 的 cvar（`ConsoleFiles.cs` 的 `!cvar.Saved` 分支），
  因此旧配置里的 `"1"` 在加载阶段被忽略，值保持默认 `"0"`。
- **autoexec 回放也忽略**：`base/autoexec.cfg` 会执行 `exec /home/config.cfg`，那是控制台命令路径，
  不是 `ConfigFile.Load`。`ConsoleBuiltins.UseSet` 对 `!cvar.Saved` 且 `Source == ExecFile` 的命令
  直接跳过；`ConsoleCommands.ExecuteCvarFallback`（不带 `uset` 的裸 cvar 行）同规则。交互式
  `uset g_show_mirrors 1` 仍可在本会话生效，但不会持久化。
- **旧键清理**：下一次正常保存 config 时，保存器只写带 `Saved` 的 cvar，旧的
  `uset g_show_mirrors "1"` 行会被移除；即使不保存，它也不会再生效。
- 验证：模拟带旧行的配置启动 → `[mirror] ready visible=False override=False cvar=0 sessionOnly=True
  modes=Disabled/Disabled`（2026-11-29 实跑）；随后按 F9（`BUSDRIVER_MAP_MIRROR=toggle`）两次启动
  前后 `config.cfg` SHA256 完全相同（`5F6D6C76…7FF189155`），且文件中不再出现该键。截图：
  `recon/mirror-hud/mirror-fix-stale-default.png`（默认无镜）、`mirror-fix-f9-toggle.png`（F9 两镜）。

## 3. 验证

### 3.1 无头自检

- `VehicleSystemsTest` 新增 **S9（24 checks）**：总数 **65 → 89**（设 `BUSDRIVER_DOOR_ANIM_SII` 的
  S6 14 项后为 103）。覆盖：两块面板按 172:330 建出、**默认（F9=0 且无转向灯）两镜隐藏且 viewport
  Disabled**、`g_show_mirrors` 为会话级 cvar、**F9 只在内存生效且不写 cvar/不标脏**、**autoexec
  回放旧配置不能重新打开**、每块独立 SubViewport 相机、默认 `Alternate` 质量档（视口=面板像素）、
  左转灯只开左镜、双闪开两镜、显式 `uset g_show_mirrors 1` 开两镜、取消回落隐藏、`HalfRes` 两块
  半尺寸且都在渲染、`Alternate` 每帧只启用一侧、左右相机在物理 +X/−X 且超出车体半宽、视方向朝后
  （点乘 0.952）、位于车头附近且高于车身中线、`FlipH` 近似生效、层号低于 V5/HUD/覆盖层、F9 绑定、
  `Suppressed` 隐藏、树暂停隐藏、主视口相机不变。
- `Ets2CoachDriveTest` 新增 **2 checks（35 → 37）**：ETS2 客车（宽体）上 rig 存在，且相机侧向
  偏移 > 车体半宽 + 0.2 m —— 证明宽度来自 AABB 而非写死。
- `VehicleDynamicsTest` 14/14 PASS（未改物理，作为兜底）。

### 3.2 性能（1080p，MapDrive 出生点 / 行驶）

`BUSDRIVER_MIRROR_PERF=1` 运行 `MapDriveTest`（vsync off + `Engine.MaxFps=0` 解除项目 60 帧上限；
off 基线各 1 块、每个质量档各 1 块 ×180 帧，Settle 30 帧）。**默认（关闭）时两块 viewport 都是
`Disabled`，Δ=0**；下表是 F9 打开后的成本，slim = 每相机专用 Environment，legacy =
`BUSDRIVER_MIRROR_LEGACY_ENV=1` 共用主环境：

| 场景 | 质量档 | slim Δmean / Δp95 | legacy Δmean / Δp95 | slim draws 增量 |
|------|--------|-------------------|---------------------|-----------------|
| 出生点静止 | `Full` | **+0.29 / −0.11 ms** | +1.53 / +1.03 ms | +155 |
| 出生点静止 | `HalfRes` | **+0.26 / +0.08 ms** | +0.98 / +0.21 ms | +160 |
| 出生点静止 | `Alternate`（默认） | **+0.16 / −0.17 ms** | +0.45 / −0.10 ms | +93 |
| 行驶中 | `Full` | **+0.42 / +0.50 ms** | +1.50 / +1.56 ms | +187 |
| 行驶中 | `HalfRes` | **+0.25 / +0.10 ms** | +1.42 / +1.77 ms | +185 |
| 行驶中 | `Alternate`（默认） | **+0.23 / +0.12 ms** | +0.72 / +0.56 ms | +97 |

结论：镜内 Environment 瘦身把行驶 `Full` 从 1.50 ms 压到 **0.42 ms**、`Alternate` 从 0.72 ms 压到
**0.23 ms**（约 −72%），原先「打开后视镜就卡」的主因（小窗重跑 SDFGI/SSAO/SSIL/SSR/glow/体积雾）
已消除；默认关闭时为 0。日志：`artifacts/mirror-slim-perf-1080.log`、
`artifacts/mirror-legacy-perf-1080.log`。

### 3.3 截图（1080p，`BUSDRIVER_MAP_MIRROR` 控制状态）

- `recon/mirror-hud/mirror-slim-default-1920x1080.png`：默认（无镜）
- `recon/mirror-hud/mirror-slim-left-1920x1080.png`：打左转向灯（只开左镜）
- `recon/mirror-hud/mirror-slim-both-1920x1080.png`：F9 覆盖（两镜）

三张都是 `BUSDRIVER_MAP_CAPTURE` 第 600 帧、默认 `Alternate` 质量档；镜内天空/环境光与主视图一致，
无 SSAO/SDFGI/glow 的二次处理。PIP 上移的对照图仍保留：`map-pip-up-1920x1080.png` /
`map-pip-up-2560x1440.png`。

## 4. 已知限制

- 相机位姿/FOV/翻转是近似，不是原版参数（§1.3）。
- **PIP 的 y 锚点与原版不同**：ghud 为 303（1024×768 基准），本项目为 156，以便让出 V5 仪表
  （1080p 顶边 684）与路线顾问（720）；x、尺寸、172:330 比例与层号均保持原版/批准值（§2.3.1）。
- **默认关闭**：只有 F9 覆盖或转向灯/双闪时出现；两镜同时可见时默认 `Alternate`（各 30 Hz，
  快速变道最多滞后 1 帧）；单侧可见时该侧每帧渲染。`Full` 已降到 0.42 ms（行驶），如需要可用
  `rig.Quality` 切换。
- 镜里能看到本车车身（真实后视镜也如此）；没有做逐车型镜面外壳网格遮挡。
- 暂停时镜面停止更新（符合“不该有镜面在渲染”）；`Quality=Off` 或默认状态下完全关闭。
