# 性能基准（P1.7）：材质/路灯/天空三档的帧时间实测

> 版本说明（2026-10-24）：当前工程为 Godot 4.8 beta1 / .NET 10（`Godot.NET.Sdk/4.8.0-beta.1`）。本文已有帧时间、截图与测试机记录来自 Godot 4.6.3，保留为历史基线；在 4.8 上运行下列基准时应另记一组结果，不能直接沿用旧数值作为当前性能。

> 目的：在材质 P1、夜景照明、天空盒三档都上线后，做一个**可复现的帧时间基线**，确认没有明显回退，
> 并为后续"完整驾驶场景 + 阴影 + 全地图"的性能工作留对照。截图/日志在 `artifacts/`（gitignore）。

---

## 1. 测量方式

`WorldLoadTestScene` 内置可选基准（`src/world/dev/WorldLoadTestScene.cs`）：

```powershell
$env:BUSDRIVER_LIGHTING="1"
$env:BUSDRIVER_SUN="0"; $env:BUSDRIVER_SKY="0"      # 或 8/8 夜景
$env:BUSDRIVER_SKY_MODE="hybrid"                    # godot | original | hybrid
$env:BUSDRIVER_BENCH="1"
$env:BUSDRIVER_BENCH_WARMUP="240"                   # 跳过开局区块流加载/编译（帧）
$env:BUSDRIVER_BENCH_FRAMES="180"                   # 统计窗口（帧）
$env:BUS_DRIVER_DEBUG_CAMERA_POS="1500,40,-900"
$env:BUS_DRIVER_DEBUG_CAMERA_TARGET="2400,30,-1600"
& '...Godot..._console.exe' --disable-vsync --path . scenes/dev/WorldLoadTest.tscn
```

- 基准启用时会把 `Engine.MaxFps` 置 0 并关闭 VSync（项目默认 `run/max_fps=60`），同时建议命令行加
  `--disable-vsync`；结束后打印一行 `BENCH ...` 并退出（`BUSDRIVER_BENCH_QUIT=0` 可常驻）。
- 输出字段：`fps_avg`、`frame_ms_avg/min/max`、`draw_calls`（`Performance.RenderTotalDrawCallsInFrame`）、
  `primitives`、`nodes`、`chunks/origins`、`materials_shader/fallback`。
- 测试机：RTX 5070 Ti / Vulkan / Forward+ / 1920×1080 / Godot 4.6.3。

---

## 2. 实测结果（sun/sky 预设 + 相机机位）

| 场景/机位 | 预设 | 天空 | fps | 帧时间 | draw calls | primitives | nodes | 说明 |
|---|---|---|---:|---:|---:|---:|---:|---|
| 城市俯瞰 `(1500,40,-900)→(2400,30,-1600)` | sun0/sky00 | hybrid | **480.0** | 2.08 ms | 979 | 334,040 | 5045 | 693 shader 材质，12 chunks / 324 origins |
| 城市街道路面 `(1200,9,-1300)→(900,2,-1800)` | sun0/sky00 | hybrid | **346.1** | 2.89 ms | 854 | 280,588 | 4732 | 同上；前景大部分被一块世界标牌遮挡 |
| 同上 | sun0/sky00 | original | 344.5 | 2.90 ms | 853 | 278,188 | 4730 | 天空三档差异 ≈ 0.5% |
| 同上 | sun8/sky08 | hybrid | **625.1** | 1.60 ms | 225 | 68,809 | 4988 | 路灯/光晕/decal 全开；夜景无太阳阴影 → 更快 |
| 同上 | sun8/sky08 | original | 622.9 | 1.61 ms | 224 | 66,409 | 4986 | 三档天空差异 < 1% |
| 同上，`BUSDRIVER_LAMP_GLOW=0` | sun8/sky08 | hybrid | 626.5 | 1.60 ms | 220 | 68,799 | 4860 | 光晕在遮挡机位成本 < 0.3% |
| 城市俯瞰 `(1500,40,-900)` | sun8/sky08 | hybrid | **681.0** | 1.47 ms | 291 | 89,018 | 5269 | 夜间可见几何更少 |

注：`frame_ms_min/max` 在快速机位几乎恒定（如 2.08/2.08），接近引擎计时粒度；用 `frame_ms_avg` 比较相对成本即可。

### 2.1 全地图（`MapDriveTest`：bus1 全 485 chunks / 6448 origins / 11,600 shader 材质）

> **2026-10-20 起**：`MapDriveTest` 默认改为**按范围流式加载**（512 m 加载 / 768 m 卸载，跟车相机；默认只保留约 9–12 chunks / 75–130 origins，出生点区块预加载后才生成车辆）。性能基准 `BUSDRIVER_BENCH=1` 会**自动切回全图模式**（等价 `BUSDRIVER_MAP_LOAD_ALL=1`），因此下表的全图数字仍可直接对比；日常驾驶/截图用流式模式，加载更快、节点数低一个量级。

`MapDriveTestScene` 也接入了同一套 `BUSDRIVER_BENCH`，并新增：
- `BUSDRIVER_LIGHTING=1` + `BUSDRIVER_SUN/SKY`：用数据 sun/sky 预设（夜景才有路灯/光晕/decal 与 hybrid 天空）；
- **流式等待**：全图 origin 按 8 个/帧加载（`OriginsPerFrame=8`），基准要等 chunk 数稳定（≈989 帧）才开始统计，否则读到的是加载期帧时间；`BUSDRIVER_BENCH_STREAMING=0` 可关闭等待；
- `BUSDRIVER_MAP_CAPTURE=<png>` + `BUSDRIVER_MAP_CAPTURE_FRAMES`（默认 1200）截图。

| 场景 | 预设 | fps | 帧时间 | min/max | slow >16.7 / >33 ms | draw calls | primitives | nodes |
|---|---|---:|---:|---|---:|---:|---:|---:|
| 全地图静止（出生点） | sun0/sky00 hybrid | **92.3** | **10.83 ms** | 9.35 / 55.27 | 3 / 1 | 7642 | 2,701,043 | 93,268 |
| 全地图静止（出生点） | sun8/sky08 hybrid（灯全开） | **66.0** | **15.15 ms** | 10.66 / 73.44 | 8 / 1 | 7340 | 2,520,733 | 99,096 |

- 材质：**11,600 个 shader 材质 / 0 fallback**（全图所有 .mat 实例，远多于 WorldLoadTest 的 719）。
- 夜景比白天慢约 1.4×：draw calls/primitive 反而更少（夜晚太阳直射无阴影），差异来自**路灯光源/光晕透明过绘制 + 节点数 +5.8k + hybrid 天空/发光材质**；夜间仍有 8/300 帧 >16.7 ms，说明 60 FPS 目标下夜景余量不大。
- 首次不做流式等待时测得 15.9 fps（62.9 ms），是加载期（只加载到 3394/7615 origins）的混合值，**不能当作稳定帧时间**。
- 截图：`artifacts/performance/map-day.png`、`artifacts/performance/map-night.png`（全图 485 chunks / 6448 origins / 11,600 材质 / 0 fallback）。

---

## 3. 结论与解读

1. **材质 P1 没有可测的 GPU 回退**：693–719 个 shader 材质、979 draw calls / 334k primitives 的视角仍是
   sub-3 ms；全图（11,600 材质 / 7642 draw calls / 2.7M primitives）白昼 92 fps、夜景 66 fps（10.8/15.2 ms），
   RTX 5070 Ti 仍有余量但与 60 FPS 的距离在夜景视角明显缩小。
2. **天空三档成本几乎相同**（original/hybrid/godot 差异 <1%）：hybrid 多一个全屏穹顶，但省去物理天空的
   部分开销，实测持平；可放心默认 hybrid。
3. **路灯/光晕在当前被遮挡机位成本 <0.3%**：双臂灯增加节点（+44%）但没有明显 GPU 代价；远景/密集街道
   （无遮挡、250 m 内几十盏灯）仍需单独基准。
4. 夜间的瓶颈反而不是光照，而是**可见几何量**；完整驾驶场景应重点测：`MapDriveTest` 全图、阴影开/关、
   车速/区块流加载 hitch、雨雾天气（透明材质 + 雾）。

---

## 4. 后续性能工作

1. ~~`MapDriveTest` 全图基准~~ **已完成**（§2.1，静止出生点；行驶中/chunk 流 hitch 仍需补测）。
2. 阴影 A/B：`BUSDRIVER_LAMP_SHADOWS=1` + 方向光阴影级联数量；对比帧时间。
3. 密集街道夜景（无前景遮挡、多盏路灯在 250 m 内）单独基准，确认 FixedSize 加法光晕过绘制上限；
   当前夜景已有 8/300 帧 >16.7 ms，需定位是灯/光晕还是 chunk 卸载/GC。
4. 若目标 60 FPS 有压力：优先降 `ShadowEnabled`、光晕 `VisibilityRangeEnd`、`LampEnergy`/灯数量，
   而不是回退材质 shader（材质成本已很低）。
