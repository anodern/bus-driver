# 夜景照明实现状态（路灯 + 车辆灯光）

> 承接 [`material-p1-status.md`](material-p1-status.md) §5-1「夜景路灯/地面光池」。本轮补齐夜间真实光源：
> **路侧路灯（sign 系统）** 与 **玩家巴士大灯/尾灯**，由 `sun_data.def` 的 `lamps` 列统一开关。
> 截图：`artifacts/night-lighting/`（gitignore，含原版贴图，不提交）。

---

## 1. 交付摘要

| 项 | 内容 |
|---|---|
| 路灯 | 新增 `src/world/NightLighting.cs`；`SignSpawner` 在生成 lamp 模型后挂 1 盏 `OmniLight3D`（暖白，灯头位置 = 模型 AABB 顶端下方 0.2 m） |
| 车灯 | 新增 `src/vehicle/VehicleLights.cs`；`VehicleLoader` 加载车辆后挂 2×前大灯 `SpotLight3D` + 2×尾灯 `OmniLight3D` |
| 开关 | `sun_data.def` 的 `lamps` 列 → `EnvironmentLighting.SyncMaterialGlobals` → `MaterialGlobals.LampsOn`；调试覆盖 `BUSDRIVER_LAMPS=1/0`、`BUSDRIVER_HEADLIGHTS=1/0` |
| 车辆坐标修正 | `VisualBody` 根部带 Y π 修正，车灯 AABB 经 `visualBody.Transform` 转到车辆局部空间后再取车头；日志自检 `beam≈(0,-0.08,1)` |
| 验证场景 | `scenes/dev/VehicleLightProbe.tscn`（夜景/黄昏车辆灯光截图，支持相机/太阳预设/车辆 SII 环境变量） |
| 构建/回归 | 构建 0 错误；`FsSmokeRunner OK`；夜景城市 599–719 个 shader 材质 / 0 fallback，无 SHADER ERROR |

---

## 2. 路灯（路侧 sign 模型）

### 2.1 实现

- 数据来源：`sign.def` sign0/sign6–13 的 `/model/lamp/lamp1..9.pmd`，由 `RoadSideSigns`/随机家具生成到道路 origin。
- `NightLighting.AttachToSign(holder, modelPath)`：`LampsOn && /model/lamp/` 时创建 `OmniLight3D`（名 `LampLight`，holder 子节点）：
  - 位置：模型局部 AABB `(center.x, max.y − 0.2, center.z)`（无效 bounds → `(0,4,0)`）。
  - 颜色 `(1.0, 0.84, 0.62)` 暖白；`LightEnergy = 9.0`；`OmniRange = clamp(高度×2.4, 8, 45)`；`OmniAttenuation = 1.0`。
  - 阴影默认**关**（`BUSDRIVER_LAMP_SHADOWS=1` 打开 A/B）；距离淡出 90 m 开始 / 120 m 结束。
  - 幂等：同名 `LampLight` 复用 + `lamp_lit` meta。
- 标定常量可用环境变量覆盖（不用改代码）：`BUSDRIVER_LAMP_ENERGY`、`BUSDRIVER_LAMP_RANGE_SCALE`、`BUSDRIVER_LAMP_RANGE_MAX`、`BUSDRIVER_LAMP_ATTENUATION`。

### 2.2 灯模型实测（lamp1..9 PMG）

- 全部沿局部 +Y 立起；灯头高度 **15–20 m**（lamp3 例外 5.6 m）；双臂灯 AABB center.x≈0，单臂灯灯位向路侧偏 0.6–2.7 m（近似，待后续按灯头网格/locator 精确化）。
- 初版 energy=2 时灯下路面照度仅 ~0.09（夜景截图偏暗），已按截图调到 **energy=9 + range=2.4h（上限 45）**；截图中路侧出现暖色光斑、建筑立面被照亮。
- 灯距 50–60 m，光池半径（16 m 高灯 range=38）≈34 m，夜间路段仍有暗带（原版 2007 也有灯间暗带；后续可加光池贴花或提高范围）。

### 2.3 验证

- `artifacts/night-lighting/city-night-street-lamps.png`（sun8/sky08，沿 origin 424 道路）：路侧暖光、建筑/招牌/路灯柱可见，路面有明暗层次；材质 719 shader / 0 fallback。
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

# 标定覆盖
$env:BUSDRIVER_LAMP_ENERGY="12"          # 路灯能量
$env:BUSDRIVER_LAMP_RANGE_SCALE="2.8"    # 光程 = 灯高 × 系数
$env:BUSDRIVER_LAMP_SHADOWS="1"          # 路灯阴影 A/B（数量多，慎用）
$env:BUSDRIVER_HEADLIGHTS="1"            # 白天强制开大灯
```

---

## 5. 已知缺口 / 下一批

1. **路灯精确灯位**：当前取 AABB 中心/顶端，单臂灯灯头实际偏向路侧 0.6–2.7 m；后续可读 lamp PMG 的 locator/灯头子网格精确化。
2. **灯光数量与性能**：bus1 有 2332 个路侧实例（多为路灯），当前仅靠 90/120 m 距离淡出 + 关阴影；需在完整驾驶场景做帧时间基准，必要时按 chunk 动态开关灯。
3. **运行中昼夜切换**：灯光只在 spawn 时按 `LampsOn` 创建；场景运行中切预设需 `VehicleLights.SetEnabled`/重建路灯（后续接入任务/天气切换时补）。
4. **光池贴花与真实灯叠加**：原版 lamp decal（加法贴花）仍常驻，真实灯亮后可能双份亮度；后续按 lamps 开关同步 decal 可见性。
5. **车灯基线**：大灯能量/角度/衰减为近似（原版 truck_light 常量不在数据内），需与参考观感做一轮标定；尾灯未接刹车增亮、转向灯。
6. **交通灯/信号灯**：`/model/flare/lamp_blinker` 等信号模型尚未接入发光/闪烁逻辑。
7. 新 `.cs` 的 `.uid` 已由 Godot 编辑器导入生成（`NightLighting`/`VehicleLights`/`VehicleLightProbeScene`），随源码提交。
