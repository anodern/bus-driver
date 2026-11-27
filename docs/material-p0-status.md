# P0 材质适配实现状态（首批 6+1 个 Shader）

> **后续 P1（色彩/雾标定 + 混合/多纹理）见 [material-p1-status.md](material-p1-status.md)。**

> 对应计划：[`material-p0-plan.md`](material-p0-plan.md)、接口契约：[`material-shader-contract.md`](material-shader-contract.md)。
> 状态：**P0 首批已落地并在真实 Godot 4.6.3（Vulkan / Forward+）工程中完成渲染验证**。
> 版本说明（2026-10-24）：上述为升级前的历史验收环境；当前工程使用 Godot 4.8 beta1 / .NET 10。下文复跑命令已更新为 4.8，原截图与测量不视作 4.8 复测结果。
> 截图证据：`artifacts/material-p0/`（已 gitignore，含原版贴图，不提交）。
> **2026-11-26 更新**：本文是 P0 历史快照。§5 的 1（色彩/雾标定）、2（路灯/光池）、3（混合变体）、4（weight tg1）、6（原版天空）、8（帧时间基准）均已在 P1/P1e/P1f 完成，见 [material-p1-status.md](material-p1-status.md)；当前 `shaders/materials/` 共 20 个 `.gdshader`，`MaterialFamily` 15 个值（14 个有效族 + `Unknown`，见 `src/core/fs/MaterialSpec.cs`）。

---

## 1. 结果摘要（实测）

| 指标 | 结果 |
|---|---|
| `.mat` 解析 | **3550 / 3550**，解析失败 0；效果族分类 **3548 / 3550 = 99.94%**（未知 2 个 = `bus.none`，原版 0-pass 不渲染，已映射为透明不可见材质） |
| Sun/Sky 预设 | `sun_data.def` **37** 条、`sky_data.def` **14** 条全部解析 |
| 家族分布 | SurfaceEnv 1385 · Surface 613 · UnlitSign 477 · SurfaceDiffuse 446 · Emissive 332 · SurfaceCutout 125 · Glass 103 · DecalOver 42 · UnlitAdd 20 · UnlitShadowSub 3 · Water 2 · Unknown 2 |
| 材质 Shader | 11 个 `shaders/materials/*.gdshader`，契约 14 个公共 uniform 逐字对齐 |
| MaterialProbe | 22 个代表材质 **22/22 使用族 shader，0 fallback**；无 `SHADER ERROR`、无 DDS 加载错误 |
| WorldLoadTest 城市场景 | **563 个 shader 材质 / 0 fallback**；无 `SHADER ERROR`、无 DDS 数据尺寸错误 |
| WorldLoadTest 大桥/水面 | 27 个 shader 材质 / 0 fallback |
| 顶点色 | PMG 静态网格 / 骨骼绑定网格 / CPU LBS 蒙皮网格全部输出 `COLOR` |
| 六面立方 | `TobjFile` 解析 6 面；`DdsTextureFactory.CreateCubemap` 可用（legacy 反射开关默认关） |
| 无头回归 | `dotnet run --project tools/BusDriver.Smoke` → `FsSmokeRunner OK`，exit 0 |
| 构建 | `dotnet build "Bus Driver.csproj"` 0 错误；Smoke 0 错误 |

---

## 2. 交付内容

### 2.1 数据层（`src/core/`，引擎无关，可无头测试）

| 文件 | 内容 |
|---|---|
| `src/core/fs/MatFile.cs`（扩展） | 全字段：`texture_name[i]`、`normalmap[i]`、`aux[0..3]`、`queue_bias`、`alpha_ref`、`matter`；`shininess` 改 `float`（数据含 `4.0001`）；新增 `MatFile(path, loadTextures:false)` 供离线扫描 |
| `src/core/fs/TobjFile.cs`（重写） | 多记录解析（2D 1 条 / cube 6 条）、`IsCube`/`Paths`/`FaceImages`、DDS 面缓存、`loadImages:false` 轻量模式 |
| `src/core/fs/MaterialSpec.cs`（新） | `MaterialFamily`/`MaterialBlend` + 分类器（去 `.fx`、token 规则、`building.day/sky/projection/road/vegetation` 兜底）+ `MaterialSpec`（语义纹理槽 base/over/gloss/reflection/normal、`Roughness`/`SpecularAmount`/`VertexColorGain`） |
| `src/core/fs/SunSkyDefs.cs`（新） | `SunDef`（ambient/diffuse/specular/environment/direction/lamps/night/sun model）与 `SkyDef`（side/top/fog color/density/rain/snow）；`SunSkyDatabase` 懒加载 + 回退 |

### 2.2 Godot 材质/纹理层

| 文件 | 内容 |
|---|---|
| `src/materials/MaterialConverter.cs`（新） | `MaterialSpec → Material`：族→shader 选择、公共/族专属 uniform 映射、`bus.none` 不可见、无 shader 时 `StandardMaterial3D` 兜底、诊断计数（Created/Fallback/ShaderMissing）、程序化水面法线（base 缺 `/procedural/water_noise` 时用可平铺正弦波法线图代替） |
| `src/materials/MaterialGlobals.cs`（新） | 当前 Sun/Sky、`NightBlend`、发光校准、`EnvironmentTint`（sun.environment × env_factor） |
| `src/materials/GraphicsSettings.cs`（扩展） | Modern/Classic + `StyleLegacyEnv`/`StyleExp2Fog`/`UsePlanarUv`/`UseVertexColor`/水流动参数 |
| `src/materials/MatMaterialFactory.cs`（改造） | Modern 路由到 `MaterialConverter`；Classic 保留原启发式 `StandardMaterial3D` |
| `src/textures/CubemapLibrary.cs`（新） | 6 面 `.tobj` → `Cubemap`（委托 `DdsTextureFactory.CreateCubemap`） |
| `src/textures/DdsTextureFactory.cs`（扩展） | `CreateCubemap`；短 mip 链健壮处理（只取第 0 级→解压→重建 mip）；空 Image 判空不抛异常 |
| `src/loaders/PmgMeshBuilder.cs` / `PmgSkinnedMeshInstance.cs`（扩展） | 输出 `ArrayType.Color`（D3DCOLOR 0xAARRGGBB → Color；静态/绑定/LBS 三条路径） |
| `shaders/materials/*.gdshader`（11 个） | `pbr_surface`、`pbr_surface_cutout`、`pbr_surface_diffuse`、`pbr_decal_over`、`pbr_surface_env`、`pbr_emissive`、`unlit_vcol_tex`、`unlit_add`、`unlit_shadow_sub`、`water`、`glass_tint` |

### 2.3 光照/环境与场景接入

| 文件 | 内容 |
|---|---|
| `src/world/EnvironmentLighting.cs`（新） | `sun_data/sky_data` → `DirectionalLight3D` + `WorldEnvironment`：颜色/能量（overbright→energy）、方向（-Z = 光线传播方向，符号待截图二次标定）、ambient（Color 源 + 关掉 SkyContribution）、指数雾（`1.45×density` 近似原版 exp²）、PhySky 色调、夜间 ambient/曝光补偿；`Apply(root, sunIdx, skyIdx)` 幂等；同步 `MaterialGlobals` |
| `src/autoload/GameBootstrap.cs` | `BUSDRIVER_GRAPHICS_PROFILE=classic` 切换旧材质 A/B |
| `src/world/dev/WorldLoadTestScene.cs` | `BUSDRIVER_LIGHTING=1` 使用数据驱动光照；可选 `BUSDRIVER_SUN/SKY`；截图日志输出材质计数 |
| `src/world/dev/MaterialProbeScene.cs` + `scenes/dev/MaterialProbe.tscn`（新） | 22 个代表材质（每族 1–3 个、贴图齐全）网格，非 headless 渲染/截图，`BUSDRIVER_PROBE_CAPTURE`、`BUSDRIVER_PROBE_LEGACY_ENV=1` |
| `tools/BusDriver.MaterialCheck/`（新） | 离线覆盖率/分类报告工具（VFS 扫描 3550 材质、纹理存在性、sun/sky 表），输出 Markdown |

### 2.4 文档

- `docs/material-p0-plan.md`：选型与阶段计划。
- `docs/material-shader-contract.md`：Converter ↔ shader 的 uniform/render_mode 接口契约。
- 本文档：实现状态与验证。

---

## 3. 如何运行/复现

```powershell
# 构建
dotnet build "Bus Driver.csproj" -v:q

# 覆盖率报告（离线，不出图）
dotnet run --project tools/BusDriver.MaterialCheck -c Release -- "base" --report="$env:TEMP\material-coverage.md"

# 材质矩阵（非 headless 才渲染）
$env:BUSDRIVER_PROBE_CAPTURE="$env:TEMP\probe.png"
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . scenes/dev/MaterialProbe.tscn

# 真实地图 + 数据驱动光照（sun0/sky00 白昼）
$env:BUSDRIVER_LIGHTING="1"; $env:BUS_DRIVER_DEBUG_CAPTURE="$env:TEMP\map.png"
$env:BUS_DRIVER_DEBUG_CAMERA_POS="1700,45,-700"; $env:BUS_DRIVER_DEBUG_CAMERA_TARGET="1500,5,-850"
& '...Godot...console.exe' --path . scenes/dev/WorldLoadTest.tscn

# 夜间（sun_data sun8 / sky_data sky08）
$env:BUSDRIVER_SUN="8"; $env:BUSDRIVER_SKY="8"   # 与 BUSDRIVER_LIGHTING=1 一起用

# A/B：旧启发式材质
$env:BUSDRIVER_GRAPHICS_PROFILE="classic"

# 标定辅助
$env:BUSDRIVER_NO_FOG="1"        # 关闭环境雾
$env:BUSDRIVER_FOG_SCALE="1.0"   # 覆盖雾密度换算比例（P1 起默认 0.83，见 material-p1-status.md §2.3；P0 时为 1.45）
```

---

## 4. 验证截图（`artifacts/material-p0/`，gitignore，不入库）

| 文件 | 内容 |
|---|---|
| `material-probe.png` | 22 个代表材质矩阵：Surface/Diffuse/Cutout/DecalOver/Env/Emissive/Unlit/Add/Sub/Glass/Water 各 1–3 个；0 fallback |
| `world-city-day.png` | 城市白昼（sun0/sky00 + 数据驱动光照），563 shader 材质 / 0 fallback；道路标线、建筑窗、植被、设施均正确出图 |
| `world-bridge.png` | 大桥/水面白昼：水面三段色（近处水色→远处地平线色）+ 程序化法线涟漪；桥体/岩石/水面材质正常 |
| `world-city-night.png` | 夜间（sun8/sky08）：招牌/自发光元素可见；**夜景整体偏暗**（路灯/地面光池属 P1，见 §5） |
| `world-classic-baseline.png` | `BUSDRIVER_GRAPHICS_PROFILE=classic` 同机位 A/B 基线（旧启发式水面 shader 有明显平铺条纹，新水面无） |

---

## 5. 已知缺口 / P1 待办（按优先级）

1. **色彩管线标定**（最高优先）：运行期 DDS→`ImageTexture` 的 sRGB 处理、AgX 曝光/雾密度比例尚未做灰卡标定；当前整体观感偏灰/偏暗。计划：MaterialProbe 加灰卡 + `sun0`/`sun12` 双预设 + 雾三点标定。
2. **夜景路灯/地面光池**：`projection`/`light` 族与 `sun.lamps` 尚未接入，`dif_lum` 亮窗覆率有限 → 夜间偏暗。
3. **混合变体**：`tintadd` 精确双 pass、`asmooth` 两 pass、decal 的 `add/mult/sub` 变体仍走近似/兜底。
4. **双纹理 weight tg1**（70 模型引用）：`MaterialSpec` 已解析 over 槽，但 Converter 目前只绑定 base；第二纹理混合未接。
5. **tg0/aux 平面 UV**：默认关闭（`GraphicsSettings.UsePlanarUv=false`），道路/地形使用网格自带 UV；`aux` 平铺语义与 gen 向量待标定。
6. **原版天空美术**：仍用 `PhysicalSkyMaterial`；原版 skybox DDS 双层（side/top）天空 shader 未接。
7. **legacy 立方反射**：开关已通，但六面朝向/手性与 `fresnel` 数值未标定，默认关闭。
8. **性能**：尚未做帧时间基准；`MaterialCache` LRU 未实现（当前依赖 `GD.Load` shader 缓存 + DDS 纹理缓存 + `Cache.LoadMat`）。
9. 法线贴图（仅 2 个材质，需 `regen_normal_maps`）、`paint` 405 个遗留材质（贴图缺失、零引用）按计划不做。

> 注：`git status` 中 `src/core/fs/SignDefLoader.cs`、`tools/BusDriver.Smoke/Sign*` 以及 `PmgFile.cs` 的改动由**另一并行任务**产生，不属于本次材质适配交付；本次新增 `.uid` 已由 Godot 编辑器导入生成（`shaders/materials/*.uid`、新 `.cs.uid`），按仓库约定需要一并提交。
