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
| 水平翻转 | 开（`TextureRect.FlipH`） | **近似**：ghud 只说 `mirror: true`，翻转规则未取证；翻转后读起来像真实后视镜 |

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
- 开关：cvar `g_show_mirrors`（默认 1，进 `config.cfg`）+ `mirror_toggle` 输入动作（F9）。
  订阅 `ConsoleCvarStore.Changed`，与 `g_show_map` 同一套路；控制台打开时 F9 不生效
  （`ConsoleInputLock`）。

### 2.5 成本阶梯（实测超预算后的降级）

1080p 实测（`BUSDRIVER_MIRROR_PERF=1`，vsync off、解除项目 `max_fps=60`；mirrors-off 基线 180 帧 +
每个质量档 180 帧，见 §3.2）：
两块 1:1 双相机 ≈1.42–1.53 ms；半分辨率（像素 1/4）≈1.30–1.49 ms——成本主要来自两次额外场景
pass 的 draw call，而不是像素；左右交替（每帧只更新一侧，各 30 Hz）≈0.71–0.85 ms。因此按
「≤1 ms」预算把发货默认档设为 **Alternate**，并保留完整阶梯：

| `MirrorQuality` | 行为 | 1080p Δmean（静止 / 行驶） |
|---|---|---|
| `Full` | 两块每帧 1:1 渲染 | 1.42 / 1.53 ms |
| `HalfRes` | 两块每帧半分辨率（1/4 像素），纹理上采样 | 1.30 / 1.49 ms |
| `Alternate`（默认） | 每帧只更新一侧，各 30 Hz | 0.71 / 0.85 ms |
| `Off` | 不显示、不渲染（低端机器/回退） | 0 ms |

`rig.Quality` 可运行时切换；cvar `g_show_mirrors=0` 与 F9 仍是最外层的用户开关。

### 2.6 与 `VehicleMultiViewCamera` 的关系

完全解耦：rig 自建 `Camera3D` 放在自己的 `SubViewport` 里，不设主视口 `Current`、不改主相机
位姿；只读取 `Target.GlobalTransform` 与车体 AABB。换车时场景把 `Target` 重绑（MapDrive /
RouteDrive 的 `vehicle` 控制台换车路径已接）。

## 3. 验证

### 3.1 无头自检

- `VehicleSystemsTest` 新增 **S9（18 checks）**：总数 **65 → 83**（设 `BUSDRIVER_DOOR_ANIM_SII` 的
  S6 14 项后为 97）。覆盖：两块面板按 172:330 建出、每块独立 SubViewport 相机、默认 `Alternate`
  质量档（视口=面板像素）、`HalfRes` 两块半尺寸且都在渲染、`Alternate` 每帧只启用一侧、左右相机在
  物理 +X/−X 且超出车体半宽、视方向朝后（点乘 0.952）、位于车头附近且高于车身中线、`FlipH` 近似
  生效、层号低于 V5/HUD/覆盖层、F9 绑定、`g_show_mirrors=0/1` 切换面板与渲染模式、`Suppressed`
  隐藏、树暂停隐藏、主视口相机不变。
- `Ets2CoachDriveTest` 新增 **2 checks（35 → 37）**：ETS2 客车（宽体）上 rig 存在，且相机侧向
  偏移 > 车体半宽 + 0.2 m —— 证明宽度来自 AABB 而非写死。
- `VehicleDynamicsTest` 14/14 PASS（未改物理，作为兜底）。

### 3.2 性能（1080p，MapDrive 出生点 / 行驶）

`BUSDRIVER_MIRROR_PERF=1` 运行 `MapDriveTest`（vsync off + `Engine.MaxFps=0` 解除项目 60 帧上限；
off 基线各 1 块、每个质量档各 1 块 ×180 帧，Settle 30 帧）：

| 场景 | 质量档 | off mean | on mean | Δmean | Δp95 | draw calls 增量 |
|------|--------|----------|---------|-------|-------|-----------------|
| 出生点静止 | `Full` | 2.84 ms | 4.26 ms | **+1.42 ms** | +0.87 | +228 |
| 出生点静止 | `HalfRes` | 2.84 ms | 4.14 ms | **+1.30 ms** | +0.77 | +249 |
| 出生点静止 | `Alternate`（默认） | 2.84 ms | 3.55 ms | **+0.71 ms** | +0.13 | +140 |
| 行驶中 | `Full` | 2.72 ms | 4.25 ms | **+1.53 ms** | +1.71 | +254 |
| 行驶中 | `HalfRes` | 2.72 ms | 4.21 ms | **+1.49 ms** | +1.63 | +237 |
| 行驶中 | `Alternate`（默认） | 2.72 ms | 3.56 ms | **+0.85 ms** | +0.75 | +116 |

结论：PIP 上移（§2.3.1）不改变渲染量，分档与上移前同量级（Alternate 0.71/0.85 ms；`Full`/`HalfRes`
仍超 1 ms）。默认仍为 `Alternate`；`Off` 作为低端回退不参与默认。日志：
`artifacts/pip-up-perf-1080.log`（上移前：`artifacts/mirror-perf-1080.log`）。

### 3.3 截图

- `recon/mirror-hud/map-pip-up-1920x1080.png`（1920×1080，MapDrive 出生点；PIP y 219..683）
- `recon/mirror-hud/map-pip-up-2560x1440.png`（2560×1440，同一机位；PIP y 293..911）

两张都是 `BUSDRIVER_MAP_CAPTURE` 在第 600 帧存图、默认 `Alternate` 质量档；上移后左面板完整露出，
不再被 V5 角落仪表压住；右面板同样清开路线顾问区域。上移前的对照图仍保留：
`map-1920x1080.png` / `map-2560x1440.png`。

## 4. 已知限制

- 相机位姿/FOV/翻转是近似，不是原版参数（§1.3）。
- **PIP 的 y 锚点与原版不同**：ghud 为 303（1024×768 基准），本项目为 156，以便让出 V5 仪表
  （1080p 顶边 684）与路线顾问（720）；x、尺寸、172:330 比例与层号均保持原版/批准值（§2.3.1）。
- 默认 `Alternate` 每侧 30 Hz（每帧更新一侧），快速变道/转弯时镜面最多滞后 1 帧；`Full` 可消除
  但 1080p 实测 +1.4 ms，超预算。
- 镜面里能看到本车车身（真实后视镜也如此）；没有做逐车型镜面外壳网格遮挡。
- 暂停时镜面停止更新（符合“不该有镜面在渲染”）；`Quality=Off` 时完全关闭。
