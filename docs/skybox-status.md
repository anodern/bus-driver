# 天空盒实现状态（原版天空 + Godot PhysicalSky，三档可切）

> 用户要求："天空盒需要同时实现原版行为和 godot 的自带天空盒"。本轮实现三档天空，默认 `hybrid`
> （原版天空视觉 + Godot 天空的光照/反射），可一键切换。截图在 `artifacts/skybox/`（gitignore，含原版贴图，不提交）。

---

## 1. 三档模式

| 模式 | 背景 | 环境光照/反射/IBL | 适用 |
|---|---|---|---|
| `godot` | Godot `PhysicalSkyMaterial`（AgX 下偏灰的物理天空） | 来自物理天空 | 想要 Godot 原生大气/太阳散射观感 |
| `original` | **原版天空贴图**（`sky_data.def` 的 side 全景 + top 天顶盖片，含太阳盘） | 也来自这张原版天空（`Sky` radiance） | 最大程度复刻 2007 原版观感 |
| `hybrid`（**默认**） | 原版天空贴图（场景里跟随相机的 `OriginalSkyDome` 穹顶覆盖背景） | 仍来自 Godot `PhysicalSkyMaterial`（`Environment.Sky` + `ReflectedLightSource=Sky`） | 原版视觉 + Godot 的 IBL/反射/天空光 |

切换（运行期下次 `EnvironmentLighting.Apply` 生效）：

```powershell
$env:BUSDRIVER_SKY_MODE = "hybrid"    # godot | original | hybrid（默认 hybrid；非法值告警后回退 hybrid）
```

三档对同一场景（WorldLoadTest，sun0/sky00）：

| `godot` | `original` | `hybrid` |
|---|---|---|
| ![](artifacts/skybox/sky-godot-day.png) | ![](artifacts/skybox/sky-original-day.png) | ![](artifacts/skybox/sky-hybrid-day.png) |

（截图是 `artifacts/` 相对路径，实际文件已生成；hybrid 与 original 的背景几乎一致，区别在水面/车身反射：hybrid 用物理天空，original 用原版天空。）

---

## 2. 原版天空的数据与投影（实测）

### 2.1 数据

- `base/def/sky_data.def`：14 条预设，字段 `Name | side.tobj | top.tobj | fogColor | fogDensity | rain | snow`，前缀 `/model/skybox/`。
  例：sky00 clear = `sky_nocloud` + `sky_noclaud_top`；sky01 cloudy = `sky0` + `sky0_top`；sky08 night = `sky_night` + `sky_night_top`。
- 贴图：side = **1024×512 RGBA8**（2:1 全景），top = **512×512 RGBA8**（天顶云图）。`sky0` 原图：顶部暗蓝带 → 中部白云 → 底部蓝色地平线带。
- **占位图**（短边 <16px）实测：sky02/09/11/12/13 的 side/top 是 2×2/4×4；sky00 的 top 是 4×4；sky03 `sky_rain.dds` 实际是 1024×512（有效）。
- 原版天空盒材质（`bus.sky` / `bus.dif.a.over`）与 `skybox.pmg` 侧面带 UV 显示：side 每 **90° 重复一次**（u 0..1 per 90°），顶盖 mesh 是带顶点 alpha 羽化的近似方形平面。

### 2.2 投影公式（`shaders/sky/original_sky.gdshader`）

```glsl
// dir = normalize(EYEDIR)（sky shader）
u = fract(atan2(dir.z, dir.x) / (2π) + 0.5) * side_u_tiling + side_u_offset;   // 默认 tiling=4.0
v = clamp(horizon_v + vertical_slope * dir.y / max(length(dir.xz), 1e-4), 0.0, 1.0);
// 默认 horizon_v=0.213, vertical_slope=1.04（实测原版侧面带：y=+7→v≈0.20、y=−2.49→v≈0.995）
```

- top 盖片：按仰角 20°→40° 羽化，径向圆盘采样（`top_radius_deg=75°`），`top_rotation_rad` 可调；top 缺失时自动关闭。
- 太阳：`to_sun = normalize(-sun.Direction)`（数据是光线传播方向），圆盘半径 1.1° + 光晕；`AT_CUBEMAP_PASS` 时跳过，避免烙进反射。
- 色调：`sky_tint = sun.SkyboxColor / 255`（线性乘子，**不加** `source_color`）；`sky_energy = clamp(Peak(sun.Ambient)/255, 0.15, 1.5)`（原版 2×顶点色×ambient 折算）；side/top 均 `source_color`。
- 阴雨/浓雾：original 档交给 Environment 的 `fog_sky_affect`；hybrid 穹顶关闭逐距离雾，用 `overcast_tint`（fog color）近似压暗。
- 标定开关：`BUSDRIVER_SKY_UTILE`（1 = 整张 360° 全景）、`BUSDRIVER_SKY_UOFFSET`、`BUSDRIVER_SKY_HORIZON_V`、`BUSDRIVER_SKY_VSLOPE`、`BUSDRIVER_SKY_ENERGY`、`BUSDRIVER_SKY_SUN=0/1`、`BUSDRIVER_SKY_SUN_RADIUS`、`BUSDRIVER_SKY_SUN_GLOW`、`BUSDRIVER_SKY_TOP_ANGLE/TOP_FEATHER/TOP_RADIUS/TOP_ROT`（对应 `SkyboxController.cs:303-306` 的 `top_angle_deg/top_feather_deg/top_radius_deg/top_rotation_rad`；旧文档写的 `TOP_START/TOP_FULL` 不存在）。

### 2.3 缺失贴图 fallback

- side 缺失（<16px 或解码失败）→ `BuildSky` 返回 `PhysicalSkyMaterial`（视觉等同 godot 档），`usedFallback=true`，hybrid 也不挂穹顶，并 `SKY_WARN` 一次。
- top 缺失 → 只画 side，不叠加顶盖。
- VFS 未挂载时不缓存失败结果，挂载后自动重试。

---

## 3. 实现结构

| 文件 | 职责 |
|---|---|
| `shaders/sky/original_sky.gdshader` | `shader_type sky`：原版 side/top 采样、太阳盘、tint/energy、overcast |
| `shaders/sky/original_sky_dome.gdshader` | `shader_type spatial`：hybrid 穹顶（球体，方向 = 世界顶点 − 相机；`unshaded, cull_disabled, depth_draw_never, fog_disabled`） |
| `src/world/SkyboxController.cs` | 模式解析、贴图/tobj 加载与缓存、`BuildSky`、`ApplyToEnvironment`、`EnsureDome/RemoveDome`、嵌套 `SkyDome`（跟随相机、`Scale = camera.Far × 0.85`、`TopLevel=true`） |
| `src/world/dev/SkyboxProbeScene.cs` + `scenes/dev/SkyboxProbe.tscn` | 独立验证场景：三模式 × 三预设截图（`BUSDRIVER_SKY_CAPTURE`） |
| `src/world/EnvironmentLighting.cs` | 集成点：`Apply()` → `ApplySkybox()`；`CreateWorldEnvironment()` 里也会应用（无 root 时 hybrid 只给物理天空，等场景侧 Apply 再挂穹顶） |

公开 API：

```csharp
public static partial class SkyboxController {
    public enum SkyMode { Godot, Original, Hybrid }
    public static SkyMode Mode { get; }
    public static Godot.Sky BuildSky(SunDef sun, SkyDef sky, out bool usedFallback);
    public static void ApplyToEnvironment(Godot.Environment environment, Node3D root, SunDef sun, SkyDef sky);
    public static void EnsureDome(Node3D root, SunDef sun, SkyDef sky);
    public static void RemoveDome(Node3D root);
}
```

- 环境光仍由 `EnvironmentLighting` 的 `AmbientLightSource.Color`（sun_data ambient）决定，三档都不改；
  hybrid/original 的 `ReflectedLightSource` 都是 `Sky`（分别为物理/原版天空），因此反射/IBL 与背景始终一致或按模式分离。
- Sky/材质按 `(mode, skyIndex, side, top)` 缓存；贴图按 tobj 路径缓存。

---

## 4. 验证

- `dotnet build "Bus Driver.csproj" -v:q` → **0 错误**。
- `SkyboxProbe`：original/hybrid/godot × sky00+sun0、sky08+sun8、sky06+sun6 全部 exit=0；无 `SHADER ERROR` / `Shader compilation failed` / `SCRIPT ERROR`。
  额外：sky01（有顶盖）、sky02（side 缺失 fallback）、`BUSDRIVER_SKY_MODE=bogus`（回退 hybrid）均按预期。
- WorldLoadTest 集成：三档各跑一次 `sun0/sky00` 截图（exit=0，材质 693–719 shader / 0 fallback）；original/hybrid 背景一致、godot 为物理天空。
- 截图（`%TEMP%\busdriver_sky_verify\` 原始；`artifacts/skybox/` 副本）：
  - `probe-hybrid-topcap.png`（sky01 原版 side+top 盖片）
  - `sky-original-day.png` / `sky-godot-day.png` / `sky-hybrid-day.png`（WorldLoadTest 同机位）
  - probe 全套 `original_*` / `hybrid_*` / `godot_*` / `*_fallback.png`

![sky01 原版侧云 + 顶盖（hybrid）](artifacts/skybox/probe-hybrid-topcap.png)

---

## 5. 已知缺口 / 风险

1. **投影是实测近似**：side 的 90° 平铺、`horizon_v=0.213`、`vertical_slope=1.04` 由 `skybox.pmg` 侧面带 UV 反推；若在实机上发现整体旋转/拉伸不对，改 `BUSDRIVER_SKY_UTILE/UOFFSET/HORIZON_V/VSLOPE` 即可，不需要改代码。
2. **顶盖近似**：原版是 mesh + 逐顶点 alpha 羽化，本实现用仰角 20°→40° smoothstep 过渡；云顶轻微拉伸/旋转可用 `BUSDRIVER_SKY_TOP_*` 调。
3. **贴图缺失**：sky02/09/11/12/13 的 side 是占位（数据里没有这套美术），自动退化为 PhysicalSky；sky00 的 top 缺失只画 side。
4. **DDS 无 mip**：贴图只有 base level，远景/掠射角可能轻微闪烁；AgX + exposure 下亮度/饱和度与原版不完全一致，`sky_energy` 是截图标定值（非逐预设实测）。
5. **hybrid 穹顶的边界情况**：`depth_draw_never` 对不透明几何遮挡正常；若玻璃/粒子排序异常，可改 `depth_draw_opaque` 或换全屏背景 quad。穹顶半径 `camera.Far × 0.85`，若远平面内有 3400–4000 m 远景地形会被穹顶挡住（可调 `DomeFarScale`）。
6. **ReflectionProbe**：穹顶是场景 mesh，可能被 ReflectionProbe 烘进去（全局 `ReflectedLightSource=Sky` 仍是物理天空）；真实场景用 probe 时需按 cull mask 排除穹顶层。
7. **环境光来源**：hybrid 只保证反射/IBL/SDFGI 来自 PhysicalSky，环境光仍是 sun_data ambient（与原版场景光一致）；若希望环境光也来自天空，需在 `EnvironmentLighting` 把 `AmbientLightSource` 改成 Sky（当前故意保留原版 ambient）。
8. **资源释放/性能**：三档的 Sky/材质/贴图全部静态缓存，切换预设不释放旧资源（14 套约几十 MB）；hybrid 每帧多一次全屏穹顶（atan/asin + 2 次贴图采样）+ radiance cubemap，需在实际驾驶场景做帧时间基准。
9. **太阳 flare 模型**：目前只画 shader 太阳盘，未接 `/model/flare/sun*.pmd` 原版 flare（可后续接 `NightLighting` 的 flare 图集方案）。
