# 夜景照明实现状态（路灯 + 车辆灯光）

> 承接 [`material-p1-status.md`](material-p1-status.md) §5-1「夜景路灯/地面光池」。本轮补齐夜间真实光源：
> **路侧路灯（sign 系统）** 与 **玩家巴士大灯/尾灯**，由 `sun_data.def` 的 `lamps` 列统一开关。
> 截图：`artifacts/night-lighting/`（gitignore，含原版贴图，不提交）。

---

## 1. 交付摘要

| 项 | 内容 |
|---|---|
| 路灯 | 新增 `src/world/NightLighting.cs`；`SignSpawner` 在生成 lamp 模型后，按模型自身 `flare.lamp*` **locator 位置**挂 1 盏暖白 `OmniLight3D` + 原版 `lamp_flare*` 图集光晕 `Sprite3D`（无 locator 才回退 AABB） |
| 车灯 | 新增 `src/vehicle/VehicleLights.cs`；`VehicleLoader` 加载车辆后挂 2×前大灯 `SpotLight3D` + 2×尾灯 `OmniLight3D` |
| 开关 | `sun_data.def` 的 `lamps` 列 → `EnvironmentLighting.SyncMaterialGlobals` → `MaterialGlobals.LampsOn`；调试覆盖 `BUSDRIVER_LAMPS=1/0`、`BUSDRIVER_HEADLIGHTS=1/0` |
| 车辆坐标修正 | `VisualBody` 根部带 Y π 修正，车灯 AABB 经 `visualBody.Transform` 转到车辆局部空间后再取车头；日志自检 `beam≈(0,-0.08,1)` |
| 验证场景 | `scenes/dev/VehicleLightProbe.tscn`（夜景/黄昏车辆灯光截图，支持相机/太阳预设/车辆 SII 环境变量） |
| 构建/回归 | 构建 0 错误；`FsSmokeRunner OK`；夜景城市 599–719 个 shader 材质 / 0 fallback，无 SHADER ERROR |

---

## 2. 路灯（路侧 sign 模型）

### 2.1 实现

- 数据来源：`sign.def` sign0/sign6–13 的 `/model/lamp/lamp1..9.pmd`，由 `RoadSideSigns`/随机家具生成到道路 origin。
- `NightLighting.AttachToSign(holder, modelPath)`：`LampsOn && /model/lamp/` 时**每个 flare locator** 建一盏 `OmniLight3D`（`LampLight_{index}`）+ 一个光晕（`LampFlare_{index}`），双臂灯两侧各一套：
  - **位置 = 模型自身 flare locator**（`PmdFile.pmgFile.locators`，名字含 `flare`，优先级 `flare.lamp` → `.small` → `_pair` → `_red`，同优先级按表序）：`Position = locator.position`（holder 局部空间）。无 locator/读取失败才回退旧 AABB `(center.x, max.y − 0.2, center.z)` 放 1 盏满能量灯并 `WarnOnce`。
  - 颜色 `(1.0, 0.84, 0.62)` 暖白；**`LampEnergy`（默认 9）是每灯杆总能量，按 locator 数均分**（双臂各 4.5、单臂 9）；`OmniRange = clamp(locator.y×2.4, 8, 45)`；`OmniAttenuation = 1.0`。
  - 阴影默认**关**（`BUSDRIVER_LAMP_SHADOWS=1` 打开 A/B）；距离淡出 90 m 开始 / 120 m 结束。
  - 幂等：按 `LampLight_`/`LampFlare_` 前缀复用/清理，保留 `lamp_lit` meta；locator 解析按模型缓存（lamp1..9 各一次），旧版固定名 `LampLight` 视为 index 0 复用。
- 标定常量可用环境变量覆盖（不用改代码）：`BUSDRIVER_LAMP_ENERGY`、`BUSDRIVER_LAMP_RANGE_SCALE`、`BUSDRIVER_LAMP_RANGE_MAX`、`BUSDRIVER_LAMP_ATTENUATION`。

### 2.2 灯位：模型 flare locator（实测）

`tools/BusDriver.MaterialCheck --locators=/model/lamp/lampN.pmd` 实测（locator 位置为模型局部坐标）：

| 模型 | locator | locator 位置 | flare 模型 | 光程 |
|---|---|---|---:|---:|
| lamp1 | `flare.lamp_pair` ×2 | (4.60, 15.80, 0) | lamp_flare_pair | 37.9 |
| lamp2 | `flare.lamp` | (−1.20, 10.87, 0.02) | lamp_flare | 26.1 |
| lamp3 | `flare.lamp.small` | (0, 5.28, 0) | lamp_flare_small | 12.7 |
| lamp4 | `flare.lamp.small` ×2 | (1.06, 7.45, 0) | lamp_flare_small | 17.9 |
| lamp5 | `flare.lamp` | (−4.79, 14.77, 0) | lamp_flare | 35.4 |
| lamp6 | `flare.lamp` | (−4.44, 15.74, 0) | lamp_flare | 37.8 |
| lamp7 | `flare.lamp` ×2 | (4.60, 19.81, 0) | lamp_flare | 45.0（封顶） |
| lamp8 | `flare.lamp` | (−1.69, 14.60, 0) | lamp_flare | 35.0 |
| lamp9 | `flare.lamp` ×2 | (2.00, 14.60, 0) | lamp_flare | 35.0 |

- 灯头高度 **15–20 m**（lamp3 例外 5.3 m）；locator 通常落在灯头壳体内部，因此光晕位置沿 +Y 抬起 0.35 m（`BUSDRIVER_LAMP_GLOW_OFFSET_Y`），避免深度测试把核心裁成"甜甜圈"。
- **lamp1/4/7/9 是双臂灯、各有 2 个同名 locator**（±X 侧）；现在两侧各有一盏灯 + 一个光晕，能量各 4.5；9 个模型合计 **13 盏灯/13 个光晕**（比单侧 +44.4%），灯杆总通量不变。
- 初版 energy=2 时灯下路面照度仅 ~0.09（夜景截图偏暗），已按截图调到 **每灯杆 energy=9 + range=2.4h（上限 45）**；截图中路侧出现暖色光斑、建筑立面被照亮。
- 夜间截图同时启用了 hybrid 天空（原版夜空 + 星星），见 §2.4 的 `city-night-double-arm-locators.png`。
- 灯距 50–60 m，16 m 高灯的光池半径（range=38）≈34 m，夜间路段仍有暗带（原版 2007 也有灯间暗带；后续可加光池贴花或提高范围）。

### 2.3 原版 flare 光晕（Sprite3D）

- 原版行为：lamp 模型 locator 名即 `flare.lamp*`，引擎在该点挂 `lamp_flare*` 模型做屏幕空间加色光晕。
- 实现：在 locator 位置创建 `Sprite3D`（名 `LampFlare`），纹理取 `/model/flare/flare.dds` 图集，`RegionRect` 由 flare 模型 PMG 的 UV 反推（`(1-v)*H` 换算；lamp_flare 系落在图集底部 `(0,384,256,128)` 暖白条带），方形拉伸 `Scale=(1,宽/高,1)`；材质全局共享一个 `StandardMaterial3D`：`Unshaded + Alpha + Add + FixedSize + Billboard + BillboardKeepScale`。
- 参数：`PixelSize=0.0007`（约 125 px；`BUSDRIVER_LAMP_GLOW_SIZE` 覆盖）、`VisibilityRangeEnd=140 m` 淡出、暖白 `(0.80,0.62,0.42)`（加法混合下压亮度）；光晕默认参与深度测试（`BUSDRIVER_LAMP_GLOW_DEPTH=0` 关闭做穿墙 A/B），`BUSDRIVER_LAMP_GLOW=0` 可整体关闭只留真实灯光。
- 图集加载与条带按模型缓存，2000+ 实例只解析/上传一次。

### 2.4 灯下贴花（lamp decal）与 lamps 联动

- `SignSpawner.AddLampDecal` 的地面光斑贴花默认跟随 `MaterialGlobals.LampsOn`：白天灯灭时隐藏、夜间显示，避免与真实灯双份亮度；`BUSDRIVER_LAMP_DECALS=1` 强制常显、`=0` 强制隐藏做 A/B。
- 可见性在 spawn 时确定；运行中切昼夜不会自动更新已生成贴花（与灯光一致，见 §5 缺口）。

### 2.5 验证

- `artifacts/night-lighting/city-night-street-lamps.png`（sun8/sky08，沿 origin 424 道路）：路侧暖光、建筑/招牌/路灯柱可见，路面有明暗层次；材质 719 shader / 0 fallback。
- `artifacts/night-lighting/city-night-lamps-locator.png`（同一夜景，locator 灯位 + flare 光晕调校后）：灯头位置正确、光晕不再整屏泛黄；材质 719 shader / 0 fallback。
- `artifacts/night-lighting/city-night-double-arm-locators.png`（双臂灯全部点亮 + hybrid 原版夜空）：13 盏灯/光晕、星光天空、建筑立面暖光；材质 719 shader / 0 fallback。
- `artifacts/night-lighting/city-day-lamps-off.png`（sun0/sky00 白天）：灯不亮、decal 隐藏（黑块是世界标牌背面，非灯光）；材质 719 shader / 0 fallback。
- `artifacts/night-lighting/city-night-busstop.png`（公交站视角）：建筑立面/绿色站牌/草地可见，不再整体死黑。

---

## 3. 车辆灯光

### 3.1 实现（`src/vehicle/VehicleLights.cs`）

- 根节点 `VehicleLights` 挂在 `VehicleController`（不挂 `VisualBody`，避免车身动画拖动灯光）。
- 前大灯 2× `SpotLight3D`：位置 = 车头 AABB 前沿内侧 0.15 m、车高 22%、左右 32% 车宽；朝向 `Ry(π)·Rx(−4.5°)`（−Z→车辆 +Z 且下俯）；`(1,0.95,0.85)`、能量 4、`SpotRange=70`、`SpotAngle=38`、`SpotAngleAttenuation=1`、阴影关、距离淡出 100/120。
- 尾灯 2× `OmniLight3D`：红色 `(1,0.15,0.08)`、能量 0.5、`OmniRange=3.5`，位于车尾。
- 开关：默认 `MaterialGlobals.LampsOn`；`BUSDRIVER_HEADLIGHTS=1/0` 覆盖；`SetEnabled(vehicle, on)` 用 `Visible + LightEnergy` 双控（Godot 4 无 `Light3D.Enabled`），能量缓存到 meta。
- **坐标修正**：`VisualBody` 根部有 Y π 修正，`NightLighting.ComputeLocalBounds` 返回 root 局部空间；车灯先把 AABB 8 角经 `visualBody.Transform` 转到车辆局部空间，车头才是 `bounds.End.Z`（否则灯会装在车尾）。日志自检 `beam=(0.00,-0.08,1.00)`。

### 3.2 验证

- `artifacts/night-lighting/vehicle-headlights-sunset.png`（sun6/sky6 黄昏 + lamps on，`VehicleLightProbe`）：车身完整、两条大灯光斑投射到路面/墙面、尾灯红点、目的地灯牌自发光正确。
- 夜景纯黑场景（sun8）中，大灯光斑清晰可见（`vlight-night2` 中间帧已确认；最终截图采用黄昏以同时展示车身与灯光）。

---

## 4. 运行/复现

```powershell
dotnet build "Bus Driver.csproj" -v:q

# 城市夜景（路灯）
$env:BUSDRIVER_LIGHTING="1"; $env:BUSDRIVER_SUN="8"; $env:BUSDRIVER_SKY="8"
$env:BUS_DRIVER_DEBUG_CAPTURE="$env:TEMP\night.png"
$env:BUS_DRIVER_DEBUG_CAMERA_POS="1200,9,-1300"; $env:BUS_DRIVER_DEBUG_CAMERA_TARGET="900,2,-1800"
& '...Godot..._console.exe' --path . scenes/dev/WorldLoadTest.tscn

# 车辆灯光
$env:BUSDRIVER_VEHICLELIGHT_CAPTURE="$env:TEMP\vlight.png"
$env:BUSDRIVER_SUN="6"; $env:BUSDRIVER_SKY="6"   # 黄昏；纯夜景用 8/8
& '...Godot..._console.exe' --path . scenes/dev/VehicleLightProbe.tscn

# 标定覆盖 / 开关
$env:BUSDRIVER_LAMP_ENERGY="12"          # 路灯能量
$env:BUSDRIVER_LAMP_RANGE_SCALE="2.8"    # 光程 = 灯高 × 系数
$env:BUSDRIVER_LAMP_SHADOWS="1"          # 路灯阴影 A/B（数量多，慎用）
$env:BUSDRIVER_LAMP_GLOW="0"             # 关闭原版 flare 光晕，只留真实灯光
$env:BUSDRIVER_LAMP_GLOW_SIZE="0.0010"   # 光晕 PixelSize（默认 0.0007 ≈125 px）
$env:BUSDRIVER_LAMP_GLOW_DEPTH="0"       # 光晕不测深度（会穿墙），默认测深度
$env:BUSDRIVER_HEADLIGHTS="1"            # 白天强制开大灯
```

---

## 5. 已知缺口 / 下一批

1. ~~双臂灯只亮一侧~~ **已完成**：lamp1/4/7/9 两侧 locator 各一盏灯 + 一个光晕（13/13），能量按 locator 均分（各 4.5），总通量不变。
2. **灯光数量与性能**：bus1 有 2332 个路侧实例（多为路灯），当前仅靠 90/120 m 距离淡出 + 关阴影；首轮基准见 [performance-benchmark.md](performance-benchmark.md)，但完整驾驶场景/密集街道仍需帧时间与过绘制基准，必要时按 chunk 动态开关灯。
3. **运行中昼夜切换**：灯光/光晕/decal 只在 spawn 时按 `LampsOn` 创建；场景运行中切预设需 `VehicleLights.SetEnabled`/重建路灯/decal 可见性（后续接入任务/天气切换时补）。
4. ~~光池贴花与真实灯叠加~~ **已缓解**：decal 默认跟随 `LampsOn`（夜间显示、白天隐藏），`BUSDRIVER_LAMP_DECALS=0/1` 可强制 A/B；亮度叠加本身未再调（夜间仍有 decal + 真实灯双份光池）。
5. **光晕观感**：当前用图集条带 + FixedSize 近似原版屏幕 flare（PixelSize 按 1080p/75° 估），FOV/分辨率变化时大小会变，需在实际相机 FOV 下标定；默认测深度以避免穿墙，但近处灯头可能被灯杆轻微遮挡。
6. **车灯基线**：大灯能量/角度/衰减为近似（原版 truck_light 常量不在数据内），需与参考观感做一轮标定；尾灯未接刹车增亮、转向灯。
7. **交通灯/信号灯**：`/model/flare/lamp_blinker` 等信号模型尚未接入发光/闪烁逻辑。
8. 新 `.cs` 的 `.uid` 已由 Godot 编辑器导入生成（`NightLighting`/`VehicleLights`/`VehicleLightProbeScene`），随源码提交。
