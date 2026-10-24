# 04 · 渲染/着色能力矩阵与仓库集成点（Godot 4.6 历史基线）

> 当前工程（2026-10-24）已升级为 Godot 4.8 beta1 / .NET 10，SDK 为 `Godot.NET.Sdk/4.8.0-beta.1`。本文保留原 4.6.3 研究的能力核对、可执行文件和实测版本；它们不代表当前安装要求或 4.8 已通过验证。新的场景复测使用 4.8 .NET 控制台，见 [AGENTS.md](../../AGENTS.md)。

> 目标：回答"原版材质/效果特性在 Godot 4.6.3 里各能精确到什么程度"，并给出可执行的集成方案。
> 证据约定：仓库结论给 `文件:行号`；Godot 结论给 docs.godotengine.org URL；`❓`=推断/待实测；`实测`=本机运行或对 `base/` 数据的统计确认。
> 本文只做只读分析，未修改除本文件之外的任何仓库文件。

## 0. 结论摘要

| 结论 | 内容 |
|------|------|
| 可原生精确 | `over` 混合、alpha scissor（`gequal 0.05/0.9`）、`depth less`、`depth always`、纹理 2D + 顶点色输入、雾色/雾密度、排序优先级（`render_priority`）；`add`/`mult` 预期等价但混合因子文档未写明，见矩阵 14/15；"逐顶点光照"只有开关级原生能力（`vertex_lighting`），语义不等于原版（见第 1 行矩阵） |
| 近似 | `add`/`mult`/`sub` 混合、PBR 反射代替原版环境立方加法、Godot 光照模型代替固定功能 ambient/diffuse/specular、`vertex_lighting` 的逐顶点 PBR、天空盒双纹理（side/top）映射 |
| 需自定义 | 逐顶点固定功能光照复刻、六面 DDS 立方反射（必须自建 Cubemap + `samplerCube`）、`tintadd`（dst=const_color）、`zfill`（只写深度）、投影贴花（`proj0`/`zeq`）、`polygon offset`、顶点色双纹理 `weight`、三纹理 `paint`、`dif_lum` 亮度掩码 |
| 不可行 | 任意固定混合因子（dst=const_color、src=dst_color 组合）直接交给硬件混合；一个 surface 多 pass 的原生多次绘制；`zgreater` 深度测试语义的完全等价；法线立方 `normcube` 的固定功能 texgen 等价 |
| 最大缺口（仓库） | 顶点色从未写入网格；`normalmap[i]`/`aux[i]`/`queue_bias`/`alpha_ref` 未解析；六面 tobj 只读第一面；无 Cubemap；无按效果族的 shader 体系；无渲染状态（混合/深度）驱动的材质工厂 |

一句话：**"经典/原版模式"必须走 `unshaded` + 手写逐顶点光照 + 按效果族拆分的 gdshader（辅助少量 `next_pass`）；"现代模式"可以保留现有 PBR 并把环境反射/法线/顶点色逐项补上，但只能算近似。**

---

## 1. 仓库现状（能力与缺口）

### 1.1 工程渲染配置

| 项 | 现状 | 证据 |
|----|------|------|
| 渲染器 | 未显式设置 `rendering/renderer/rendering_method` → 桌面默认 Forward+ | [`project.godot:274-289`](../../project.godot) 无 renderer 段；Forward+ 为桌面默认 [G10] |
| 抗锯齿/阴影 | MSAA 3D=1、方向/位置阴影软过滤=4、各向异性=3 | `project.godot:276-289` |
| 默认环境 | `res://default_env.tres`：PhysicalSkyMaterial + SDFGI + AGX 色调映射 | `project.godot:288`、`default_env.tres:1-30` |
| 场景光照 | 固定 `OutdoorSceneLighting`（太阳 + WorldEnvironment），不用 `Mission.sun_idx/sky_idx` | `src/world/OutdoorSceneLighting.cs:10-79`、`docs/world-pipeline.md:146`、`docs/parity-checklist.md:84-85` |
| 画质档 | 仅 `Modern`/`Classic` 两档开关，无逐特性开关 | `src/materials/GraphicsSettings.cs:3-10` |

### 1.2 材质管线

| 环节 | 现状 | 证据 |
|------|------|------|
| 材质文件解析 | 只解析 `material`、`texture[i]`、`ambient/diffuse/specular/env_factor/tint/tint_opacity/shininess` | `src/core/fs/MatFile.cs:10-20,35-61` |
| 未解析但数据里存在的键 | `normalmap[0]`（2 个）、`aux[N]`（191 处）、`queue_bias`（18）、`alpha_ref`（1）、`matter`、`texture_name` | 实测扫描；例 `base/automat/7f/ed0a26.mat:3`、`base/material/road/asphalt.mat:1-8`、`base/material/decal/ai_light.mat:4`、`base/model/vegetation/spruce.mat:4` |
| 已解析但未使用 | `ambient`、`specular`、`shininess`、`env_factor`、`tint`、`tint_opacity` 全部未参与材质构建 | `src/materials/MatMaterialFactory.cs`（全文件只用 `diffuse`/`shader`/`tobjs`） |
| 分类 | 按 shader 名字子串分 6 类：Standard/AlphaCutout/Unlit/Env/Emissive/Water | `src/materials/MatShaderClass.cs:26-58` |
| Modern profile | 4 个 gdshader：PBR / dif_lum / unlit / water；PBR 支持 albedo+normal+alpha scissor+depth_bias | `src/materials/MatMaterialFactory.cs:59-135`、`shaders/world_pbr.gdshader:1-41` |
| Classic profile | `StandardMaterial3D`（unshaded/alpha scissor/emission 三种粗粒度映射） | `src/materials/MatMaterialFactory.cs:22-57` |
| 法线贴图判定 | 只看 `mat.shader` 含 `nmap/normal` 或路径含 `normal/nmap/_n.tobj`，不看 `normalmap[i]` | `src/materials/MatMaterialFactory.cs:182-194` |
| 深度偏移 | 仅 decal 类的顶点沿世界法线推 0.002 m | `src/materials/MatMaterialFactory.cs:110-113`、`shaders/world_pbr.gdshader:15-24` |
| 使用点 | PMG 网格、道路条带、Prefab、建筑、地形条带 | `src/loaders/PmgMeshBuilder.cs:225-238`、`src/roads/RoadMeshGenerator.cs:753`、`src/world/PrefabTerrainMeshBuilder.cs:324`、`src/world/BuildingSpawner.cs:855` |

当前管线相对原版数据的能力缺口（均由 §1.4/§1.6 数据事实支撑）：

1. 混合/深度/alpha-ref/排序状态完全没有进入材质（原版 `.rs` 状态 138 个文件里有 6 种 blend 组合、4 种 depth func、offset、alpha ref 0.05/0.9）。
2. 环境立方反射只有分类名 `Env`，没有实现：六面 tobj 只读第一面，也没有 `samplerCube`。
3. 顶点色（2450/2450 网格都有）从未进入 `ArrayMesh`；原版效果程序明确声明 `COLOR0` 并把 `primary` 乘进纹理组合。
4. 多纹理族（`weight`/`paint`/`mask`）只用了 `tobjs[0]`，其余贴图丢失。
5. 没有按效果族（rfx family）区分的 shader，只有 4 个“大锅”shader；无法表达 `add.env`/`tintadd`/`decal`/`fog` 的逐材质差异。

### 1.3 纹理与网格数据通道

| 项 | 现状 | 证据 |
|----|------|------|
| TOBJ | 每个 tobj 只读第一条路径、只加载一张 2D DDS；**六面立方纹理会丢 5 面** | `src/core/fs/TobjFile.cs:35-57,59-79` |
| 六面 tobj | 1018 个 tobj 中 4 个是 6 面（`vehicle_reflection`/`generic_reflection`/`water_reflection`/`system/special/normcube`），每面一条独立路径、无 DDS cube caps | 实测解析 `base/material/environment/vehicle_reflection.tobj`、`base/system/special/normcube.tobj` |
| DDS | 支持 DXT1/3/5、BC7、RGBA8 与 mip 链；**不识别 `DW_CAPS2` 立方标志，也不处理 6 面布局** | `src/core/fs/DdsFile.cs:32-75`、`src/core/fs/DdsImageData.cs:11-18` |
| DDS 实测 | `base/` 下 1004 个 dds 均无 cube caps → 立方纹理确为 6 张 2D DDS，不是单文件 cubemap | 实测扫描（PowerShell 读文件头 `dwCaps2`） |
| Godot 纹理 | 只产出 `ImageTexture`；无 sRGB 标记、无 cubemap、无压缩纹理缓存上限 | `src/textures/DdsTextureFactory.cs:8-39` |
| PMG 顶点数据 | 解析 position/normal/uv/color；`color` 为每顶点 uint（ARGB 序待确认 ❓） | `src/core/fs/PmgFile.cs:231-235,333-362` |
| 顶点色实测 | 2450/2450 网格都有 color 数组；首顶点 `FF7F7F7F` 占 1854 个（中灰、A=1）；2074 个网格整网格常量；alpha 绝大多数为 255；38 个网格 alpha 在 85..86 | 实测扫描全部 567 个 PMG |
| COLOR2 / TANGENT | 全部 2450 个网格 `vertColor2Offset`、`vertTangentOffset` = -1（无数据） | 同上；字段见 `src/core/fs/PmgFile.cs:219-228` |
| UV2 | PMG 只有一套 UV，无第二通道；`ArrayType.TexUV2` 从未写入 | `src/core/fs/PmgFile.cs:233,346-350`、`src/loaders/PmgMeshBuilder.cs:603-648` |
| 网格输出 | 每 PMG mesh → 一个 `ArrayMesh`（单 surface），材质用 `MaterialOverride` 挂到 `MeshInstance3D`；骨骼网格走单独实例 | `src/loaders/PmgMeshBuilder.cs:203-238,330-338`、`src/loaders/PmgSkinnedMeshInstance.cs:283-315` |
| 顶点色基建 | `MeshAccumulator` 已支持写 `ArrayType.Color`（仅道路调试条带用过） | `src/loaders/MeshAccumulator.cs:33-49`、`src/world/PrefabLaneDebugBuilder.cs:159-161` |
| 线贴花 | 道路线通过抬升 2 cm 避免 z-fighting（无深度偏移机制） | `src/roads/RoadMeshGenerator.cs:492`、`docs/world-pipeline.md:27` |

### 1.4 数据规模实测（`base/`，只读扫描）

| 统计 | 数值 |
|------|------|
| `.mat` 文件 | 3550；distinct `material` shader 名 **93** |
| shader 名 top | `bus.dif_spec.add.env.fx` 522、`bus.dif_spec.fx` 441、`bus.paint.dif_mask.add.spec.add.env.fx` 405、`bus.dif.fx` 297、`bus.dif_lum.fx` 267、`bus.building.add.env.day.fx` 228、`bus.sign.fx` 185、`bus.none_spec.add.env.tintadd.fx` 100、`bus.dif.weight.dif.tg1.fx` 87、`bus.dif_spec.add.env.tintadd.fx` 66 |
| 贴图槽 | `texture[0]` 3163、`texture[1]` 1678、`texture[2]` 455，另约 381 个用裸 `texture` 键 |
| 材质字段 | `specular`/`shininess` 2955、`ambient`/`diffuse` 2880、`tint` 2427、`tint_opacity` 112、`env_factor` 39、`queue_bias` 18、`alpha_ref` 1、`normalmap[0]` 2 |
| 效果定义 | `.rfx` 2029、`.rs`（渲染状态）138；每个 rfx 通常 10 个 technique（`arb/arb1/arb2/nv1x/nv2x/nv3x/nv4x/r2xx/sm2x/sm3x`）；`pass_count=2` 的 63 个 |
| 效果程序 | `.vgl` 177、`.fgl` 61、`.vp` 293、`.fp` 60、`.nvrc` 61、`.atifs` 29、`.vso` 118、`.pso` 60、`.nvfp` 30 |
| 状态枚举 | depth func = less/equal/greater/always；write = true/false；offset = true；cull = back；blend src ∈ {src_alpha, dst_color, zero}，dst ∈ {one, one_minus_src_alpha, one_minus_src_color, src_color, const_color, zero}；alpha func = gequal，ref = 0.05/0.9 |
| tobj | 1018（4 个六面，1014 个单面） |
| dds | 1004（无 cube caps） |
| pmg | 567 文件 / 2450 网格 |

### 1.5 材质使用点与验证场景

| 使用点 | 现路径 | 备注 |
|--------|--------|------|
| PMG 模型（世界/建筑/装饰） | `src/loaders/PmgMeshBuilder.cs:225-238,330-338` | 每 PMG mesh 一个材质槽 |
| 车辆车身/车轮 | `src/loaders/VehicleModelGeometry.cs:85-91`、`src/loaders/VehicleWheelVisualBuilder.cs:15-16` → `PmgMeshBuilder.Build` | 与世界上模型同一工厂；车辆专属材质差异目前未体现 |
| 道路条带/标线 | `src/roads/RoadMeshGenerator.cs:753` | 每 surface 一个 `MaterialOverride` |
| Prefab 路面/地形 | `src/world/PrefabMeshBuilder.cs:55`、`src/world/PrefabTerrainMeshBuilder.cs:324` | PDD 程序化几何 |
| 建筑表面 | `src/world/BuildingSpawner.cs:855` | 连续/基础/装饰件 |
| 调试/占位几何 | `BuildingSpawner.cs:861`、`PrefabMeshBuilder.cs:61`、`RoadMeshGenerator.cs:759`、`VehicleTestWorld.cs:25,50` | 用 `StandardMaterial3D` 兜底 |
| 验证场景（`scenes/dev/`） | `FsSmokeTest`（VFS/解析）、`WorldLoadTest`（全图+截图）、`MapDriveTest`（地图+车辆）、`VehicleLoadTest`、`WheelPhysicsTest`、`TractorTrailerTest`、`MoverAnimTest` | 目前没有"材质族矩阵"专用场景；建议新增 `MaterialProbe.tscn`（见 §6） |

### 1.6 原版效果系统的关键语义（数据文件观测）

- `.mat` 的 `material` 名字去掉 `.fx` 后，64/93 能直接命中 `base/effect/**/<name>.rfx`；其余 `wos.*` 等在本 `base/` 中无对应 rfx（属于未随本包提供/默认族 ❓）。
- 顶点程序声明 `v.color : COLOR0`、`v.normal`、`tex_coord_0/1` 与 `mv_matrix/p_matrix`；多数族 fragment 用固定功能纹理组合器：`bus.dif_spec_add_env` pass1 为 `result = 2 * primary * tex[0]`（`2×` 过亮），`alpha = primary * tex[0]`；`ffix { modulate }` 等于 `tex × primary`。
- `add.env` 的第二个 pass：`result = const * tex[1]`，其中 `tex[1]` 是 `samplerCUBE`（反射立方），`const` 是 `environment`（`sun_data.def` 的 environment 颜色），状态 `src_alpha/one` → 加法混合；pass2 的 alpha = `primary * tex[0]`。这就是"环境立方加法反射"。
- `tintadd` 变体把第二 pass 状态换成 `src_alpha/const_color`（`base/effect/bus/rs/x_xxxxx_tintadd.rs`）：`C = src.rgb*src.a + dst.rgb*tint`；`tint` 与 `tint_opacity` 如何组合成 blend constant 待定 ❓。
- `dif_lum`：`result = lerp(tex[0].a, tex[0], prev)` —— 纹理 alpha 是亮度掩码而非镂空（与 `shaders/world_dif_lum.gdshader:4-20` 的假设一致）。
- `dif_weight_dif`：`result = lerp(primary.a, tex[1], tex[0])` 再 `2*primary*prev` —— 双纹理混合且顶点色参与，具体通道语义 ❓。
- `paint` 三纹理 pass1：`lerp(tex[0].a, const, const.a)` 与 `prev*tex[0]`（漆色来自贴图 alpha 掩码）；pass2 用 `const*tex[1]` + `samplerCUBE`。对应 `.mat` 的 `texture[0..2]`（漆面/光泽遮罩/反射）。
- `.fog` 变体 + `sky_data.def` 的雾色/密度；`.decal` 用 depth offset；`.zeq`/`.proj0` 是投影纹理 + 深度 equal；`.zfill` 只写深度；`.asmooth` 用 alpha ref 0.9 做平滑透明。
- `sun_data.def`（`base/def/sun_data.def:7-9` 注释即列定义）每行 = 名称 / ambient / diffuse / specular / environment / skybox 色 / 太阳方向 / lamps / night / 太阳模型；diffuse 存在 >255 的过亮值（如 `sun12: 406 409 397`，`sun_data.def:32`）。`sky_data.def:9-22` 每行 = 天空贴图 / top 贴图 / 雾色 / 雾密度 / rain / snow。

---

## 2. Godot 4.6 能力核对（文档已核对）

### 2.1 空间着色器 render_mode（[G1]）

| render_mode | 含义/用途 | 与原版对应 |
|-------------|----------|-----------|
| `blend_mix` / `blend_add` / `blend_sub` / `blend_mul` / `blend_premul_alpha` | 固定混合模式 | `over`/`add`/`sub`/`mult`（`sub` 语义不同，见 §3） |
| `depth_draw_opaque/always/never` | 深度写 | `write:true/false` |
| `depth_prepass_alpha` | 透明几何做不透明深度预通道 | `zfill` 的替代拼法（近似） |
| `depth_test_disabled` / `depth_test_default` / `depth_test_inverted` | 深度测试 | `always` / `less`（Forward+ 中恰好同深度会被丢弃）/ 反向 |
| `unshaded` | 不走光照 | 原版 `flat`/固定功能关闭光照的替代 |
| `vertex_lighting` | **逐顶点光照**（且 `light()` 不会运行） | 原版固定功能逐顶点光照的近似 |
| `shadows_disabled` / `ambient_light_disabled` / `shadow_to_opacity` / `fog_disabled` | 关闭/改写各通道 | 按需禁用雾/阴影 |
| `alpha_to_coverage(_and_one)` | alpha 抗锯齿/覆盖 | `.asmooth` 的近似 |
| `skip_vertex_transform` / `world_vertex_coords` | 手动变换/世界空间顶点 | 用于自定义深度偏移 |
| Stencil `read/write/*`（实验性，仅透明 pass 可读） | 模板 | 可选高级手段，不建议依赖 |

**注意**：Godot 不暴露任意混合因子（无 `glBlendColor`/`glBlendFuncSeparate` 级别的 API）；`render_mode` 只有上述固定组合。

### 2.2 相关内建变量与函数（[G1][G2]）

- 顶点：`VERTEX/NORMAL/TANGENT/BINORMAL/UV/UV2/COLOR/CUSTOM0-3/POSITION`；`POSITION` 一旦写入即接管投影（可与 `skip_vertex_transform` 配合做深度偏移）。`COLOR` 被限制在 `[0,1]`。
- 片元：`ALBEDO/ALPHA/ALPHA_SCISSOR_THRESHOLD/METALLIC/ROUGHNESS/SPECULAR/EMISSION/NORMAL_MAP/NORMAL_MAP_DEPTH/AO/RIM/FOG/RADIANCE/IRRADIANCE`；`NORMAL_MAP` 只在切线空间、蓝通道被重建。
- `light()`：每像素每光源调用；可用 `LIGHT`（视空间方向）、`LIGHT_COLOR`（颜色×energy×PI）、`ATTENUATION`、`SPECULAR_AMOUNT`、`LIGHT_IS_DIRECTIONAL`、`DIFFUSE_LIGHT/SPECULAR_LIGHT`。**`vertex_lighting` 开启时 `light()` 不执行**。
- `hint_screen_texture` + `SCREEN_UV`、`hint_depth_texture`：3D 中屏幕纹理在"不透明之后、透明之前"拷贝一次，透明物体不会出现在该纹理中，多个透明物读同一份拷贝（不能叠加）[G7]。
- `instance uniform`（每实例参数，最多 16 个、不支持纹理）与 `global uniform`（全局，`RenderingServer.global_shader_parameter_set`）[G2]。
- 着色器预处理器（4.4+）：`#define/#if/#include`，`#include` 仅接受 `.gdshaderinc`，绝对 `res://` 路径可用；内置 `RENDERER_FORWARD_PLUS` 等宏 [G3]。
- `source_color` 提示：Forward+/Mobile 中 sRGB 颜色贴图必须加，否则发白 [G2]。

### 2.3 环境/光照/反射/雾

- `Environment`：`fog_enabled/fog_mode(FOG_MODE_EXPONENTIAL/FOG_MODE_DEPTH)/fog_light_color/fog_density/fog_sky_affect/fog_aerial_perspective`、`ambient_light_source/AMBIENT_SOURCE_COLOR/AMBIENT_SOURCE_SKY`、`reflected_light_source`、`tonemap_*`、`ssr_enabled`、`sdfgi_enabled` [G5]。
- `DirectionalLight3D`/`SpotLight3D`：`light_color`（可 overbright）/`light_energy`/`light_specular`/`shadow_*`；`SpotLight3D.spot_angle` 是**半角**、`spot_range`、`spot_attenuation`（0..2 物理衰减）、`spot_angle_attenuation`；方向光沿节点 `-Z` 方向发光 [G6]。
- `ReflectionProbe`：捕获场景为 cubemap，`update_mode`（一次/每帧）、`intensity`、`box_projection`、`interior`；Forward+ 不限数量 [G13]。
- `Cubemap`：6 层纹理，顺序 **X+, X-, Y+, Y-, Z+, Z-**（Godot 坐标系，Y+ 上、Z- 前）；`ImageTextureLayered.create_from_images(images)` 创建；第一张图决定尺寸/格式/mip；不能直接塞进 `PanoramaSkyMaterial`，需要 `shader_type sky` 的 `samplerCube` [G8]。
- `ArrayMesh`：`add_surface_from_arrays` 每个 surface 一套材质；`regen_normal_maps()` 为各 surface 重新生成切线（法线贴图前提）[G9]。
- `Material`：`next_pass` 可再画一遍，但**不保证紧跟在源材质之后**（由属性/`render_priority`/距离决定）；`render_priority` 范围 -128..127，只影响透明物排序，不改变透明 vs 不透明、动态不透明网格的内部顺序 [G11]。
- `Decal` 节点：屏幕空间投影到不透明/透明表面（Forward+/Mobile），**不能用自定义 shader**，有 `albedo_mix`/`normal_fade`/`distance_fade`/`sorting_offset` [G12]。

### 2.4 文档 URL 索引

- [G1] spatial shader：<https://docs.godotengine.org/en/stable/tutorials/shaders/shader_reference/spatial_shader.html>
- [G2] shading language：<https://docs.godotengine.org/en/stable/tutorials/shaders/shader_reference/shading_language.html>
- [G3] shader preprocessor：<https://docs.godotengine.org/en/stable/tutorials/shaders/shader_reference/shader_preprocessor.html>
- [G5] Environment 类：<https://docs.godotengine.org/en/stable/classes/class_environment.html>
- [G6] Light3D / SpotLight3D 类：<https://docs.godotengine.org/en/stable/classes/class_light3d.html>、<https://docs.godotengine.org/en/stable/classes/class_spotlight3d.html>
- [G7] screen-reading shaders：<https://docs.godotengine.org/en/stable/tutorials/shaders/screen-reading_shaders.html>
- [G8] Cubemap 类：<https://docs.godotengine.org/en/stable/classes/class_cubemap.html>；ImageTextureLayered：<https://docs.godotengine.org/en/stable/classes/class_imagetexturelayered.html>
- [G9] ArrayMesh 类：<https://docs.godotengine.org/en/stable/classes/class_arraymesh.html>
- [G10] 渲染器概览（Forward+ 默认）：<https://docs.godotengine.org/en/stable/tutorials/rendering/renderers.html>
- [G11] Material 类：<https://docs.godotengine.org/en/stable/classes/class_material.html>
- [G12] using decals：<https://docs.godotengine.org/en/stable/tutorials/3d/using_decals.html>
- [G13] reflection probe 类：<https://docs.godotengine.org/en/stable/classes/class_reflectionprobe.html>

---

## 3. 特性矩阵（逐项判定）

判定：✅ 原生精确 · 🟡 近似 · 🔧 需自定义 · ❌ 不可行（括号内为代价）。

| # | 原版需求 / 原版机制（数据证据） | Godot 机制 | 判定 | 原因 / 代价 |
|---|--------------------------------|-----------|------|-------------|
| 1 | 逐顶点光照（顶点程序只传 POSITION/NORMAL/COLOR0，光照由固定功能完成） | `render_mode vertex_lighting`；或 `unshaded` + 手写 | 🟡/🔧 | 原生开关是逐顶点 PBR，不是原版 ambient+diffuse+specular 公式；精确复刻需 `unshaded` + 自定义 uniform 光照（丢弃 Godot 阴影/聚光灯自动参与） |
| 2 | 太阳：`sun_data.def` 的 diffuse/ambient/方向（`base/def/sun_data.def:7-32`） | `DirectionalLight3D` + `Environment.ambient_light_*` | 🟡 | 方向可精确映射（节点 -Z）；颜色/能量模型不同（原版 2×overbright、固定功能 clamp），需按预设换算 energy/色调 |
| 3 | diffuse 过亮 >255（`sun12: 406 409 397`） | `light_color` 可 overbright + `light_energy` | 🟡 | 颜色归一 + energy=max/255 可表达亮度，但 clamp 行为与固定功能不同 ❓ |
| 4 | truck 聚光灯（固定功能 GL spot） | `SpotLight3D`（range/angle/attenuation） | 🟡 | 半角 vs 全角、衰减曲线需标定；原版常量来源待确认 ❓；每车 2 盏可用 `light_cull_mask` 限制影响层 |
| 5 | 环境立方反射：pass2 `const*tex[1]` 加法 | 自定义 `samplerCube` + `EMISSION`/加法 pass | 🔧 | 无法用 Environment 反射源精确复刻（那是 PBR 反射，不是"常量色×立方"直接加法）；需 6 面 Cubemap + 手写 |
| 6 | 六面 DDS（4 个 6-entry tobj，实为 6 张 2D DDS） | `Cubemap.create_from_images`（X+/X-/Y+/Y-/Z+/Z-） | 🔧 | 必须扩展 TobjFile 读 6 条路径；DXT 需解压后 `GenerateMipmaps`；面朝向/符号需实测 ❓ |
| 7 | 法线立方 `normcube`（效果 pass2 的 `samplerCUBE normcube` + fresnel 通道） | 自定义 `samplerCube` 采样 | 🔧 | Godot 没有固定功能 texgen；需自行计算反射向量并用法线立方扰动（原版 fresnel 通道语义 ❓） |
| 8 | 顶点色参与光照/贴图（顶点程序 `COLOR0`，组合器 `primary` 含顶点色） | `ArrayType.Color` + `COLOR` 内建 | 🔧 | 仓库未输出顶点色；补 `PmgMeshBuilder` 输出 Color[] 即可，shader 里 `ALBEDO *= COLOR.rgb`；注意 Godot 将 `COLOR` 限制在 [0,1]（原版数据本就是 0..1） |
| 9 | 顶点 alpha 驱动的双纹理 `weight`（`lerp(primary.a, tex[1], tex[0])`） | 自定义 shader 双 sampler + `COLOR.a` | 🔧 | 需两个 sampler + `aux[i]` UV 缩放；通道语义需专项确认 ❓；仓库现在只采样 tex0 |
| 10 | 三纹理 `paint`（漆色/光泽遮罩/反射立方） | 自定义 shader 三 sampler | 🔧 | 需解析 `texture[1..2]` 并按 paint 族语义组合；当前 PBR shader 只用一个 albedo |
| 11 | `dif_lum`：alpha 作亮度掩码 | 现有 dif_lum shader 思路 | 🟡 | 现实现 `ALBEDO=base*(1-lum); EMISSION=base*lum*2` 与原版组合器 `lerp(tex.a, tex, prev)` 公式不等价，需按原版重写 |
| 12 | `tintadd`：dst 因子 = const_color（`src_alpha/const_color`） | 无自定义混合因子 | 🔧/❌ | 硬件混合无法直接表达；见 §4.3 五条路线（`next_pass` 双 pass / 屏幕纹理手算 / 近似 alpha / 后处理 / 放弃） |
| 13 | `over`：`src_alpha/one_minus_src_alpha` | `blend_mix` + `ALPHA` | ✅ | 语义一致 |
| 14 | `add`：`src_alpha/one` | `blend_add`（默认 SRC_ALPHA/ONE ❓因子需实测） | 🟡/✅ | 语义预期一致；Godot 未在文档写明具体因子，需一次实测确认 |
| 15 | `mult`：`dst_color/zero` | `blend_mul` | 🟡 | 预期 `src*dst`，但文档只写"multiplicative"，因子需实测 |
| 16 | `sub`：`zero/one_minus_src_color` → `dst*(1-src)` | `blend_sub`（dst-src） | 🟡/🔧 | 公式不同：`dst-src` ≠ `dst*(1-src)`；需屏幕纹理手算或近似 |
| 17 | alpha test：`gequal 0.05/0.9`、`alpha_ref:0.5` | `ALPHA_SCISSOR_THRESHOLD`（低于阈值 discard） | ✅ | 阈值直接映射（原版通过 = alpha≥ref；Godot 丢弃 alpha<threshold） |
| 18 | `depth func less` | 默认深度测试（Forward+ 中同深度丢弃） | ✅/🟡 | 默认即 less；Forward+ 会额外丢弃同深度像素（对 coplanar 是好事，对 decal 需注意） |
| 19 | `depth func equal`（`zeq`/`proj0` 投影） | `depth_test_default` + 深度偏移；或 `Decal` 节点 | 🔧 | 无 equal 模式；Decal 是原生投影替代（但不能自定义 shader、混合模式受限）；否则需手算深度或偏移 |
| 20 | `depth func greater` | `depth_test_inverted` 可"丢弃在前面的像素"，非相等 | 🟡/❌ | 语义接近但不等价；真正的 zgreater 只剩 `POSITION` 手写/多 pass |
| 21 | `depth func always` | `depth_test_disabled` | ✅ | 直接对应 |
| 22 | `offset:true`（polygon offset） | 无 polygon offset API | 🔧 | 见 §4.4：顶点/`POSITION` 深度偏移或 Decal；无斜率缩放因子 |
| 23 | `zfill`：只写深度不写颜色 | 无 color write mask | 🔧/❌ | 见 §4.4；可用 `depth_prepass_alpha` 拼（只写深度的那一遍 + alpha=0 的颜色遍），代价是 2 次绘制且需实测 |
| 24 | 雾：`.fog` 变体 + `sky_data.def` 雾色/密度（`sky00: 140 133 154, 0.0015`） | `Environment.fog_light_color/fog_density/FOG_MODE_EXPONENTIAL` | 🟡 | 颜色可精确；密度语义（指数系数）需标定；逐材质关闭用 `fog_disabled`，逐像素改写用 `FOG` 内建 |
| 25 | 天空：side/top 双贴图 + 太阳模型 pmd（`sky_data.def:9-22`、`sun_data.def` 太阳模型列） | `shader_type sky` + `samplerCube`/双 sampler；或 `PhysicalSkyMaterial` | 🔧/🟡 | 天空贴图映射方式未知 ❓；太阳不能用几何模型，需在 sky shader 里画盘 + Glow 近似 |
| 26 | `.decal` 变体（offset + 贴花） | 手写深度偏移材质 / `Decal` 节点 | 🔧 | 现有 `world_pbr.gdshader` 已用世界法线推 0.002m 近似；`Decal` 更适合投影类 |
| 27 | 多 pass（63 个 rfx `pass_count=2`：如 `bus.dif_spec.add.env` = 光照 + 加法反射） | 单 pass 内合并（多数可加性合并）；或 `Material.next_pass` | 🟡/🔧 | 单材质只能画一次；`next_pass` 顺序不保证紧跟（[G11]）→ 与其它透明物可能交错；最优是把 add.env 合并进主 shader 的 `EMISSION`/加法项 |
| 28 | `queue_bias:3/5` 排序（18 个材质） | `Material.render_priority`（-128..127） | 🟡 | 只能影响透明物相对顺序；原版 queue_bias 是否也参与 opaque 排序 ❓；建议先做 `priority = clamp(round(queue_bias*k), -128, 127)` 并用重叠透明场景标定 |
| 29 | sRGB/DXT 纹理 | `source_color` + `Image.Format.Dxt*` | 🟡/❓ | 运行期 `ImageTexture` 的 sRGB 处理与导入纹理不同（可能发白），需实测；见 §6 |
| 30 | `asmooth`（alpha ref 0.9 + blend） | `alpha_to_coverage` 或 alpha scissor | 🟡 | 原版是平滑 alpha 边缘；Godot 可用 alpha-to-coverage，观感近似 |

---

## 4. 重点难点逐项方案

### 4.1 太阳与 truck 聚光灯映射

`sun_data.def` 每行有 ambient/diffuse/specular/environment/skybox/方向/lamps/night/太阳模型。建议映射：

```csharp
// sun_data_t -> DirectionalLight3D + Environment（Classic 档）
var diff = raw.diffuse;                       // 0..409 的整型 RGB
float peak = MathF.Max(1f, MathF.Max(diff[0], MathF.Max(diff[1], diff[2])));
sun.LightColor = new Color(diff[0]/peak, diff[1]/peak, diff[2]/peak);
sun.LightEnergy = peak / 255f;                 // 过亮部分转成 energy
var dir = new Vector3(raw.dir[0], raw.dir[1], raw.dir[2]).Normalized();
sun.Basis = Basis.LookingAt(dir, Vector3.Up);  // Light3D 沿 -Z 发射；方向符号需原版对照 ❓
env.AmbientLightSource = Godot.Environment.AmbientSource.Color;
env.AmbientLightColor = ToColor(raw.ambient);  // 0..255 -> /255
env.AmbientLightEnergy = 1.0f;
env.FogLightColor = ToColor(sky.fogColor);     // sky_data.def
env.FogDensity = sky.fogDensity;               // 指数雾系数；尺度和原版差异需标定 ❓
```

- specular（300/255）不能直接给 Godot 光照模型当高光强度：Classic 档把它作为自定义 shader 的 `specular_color` uniform；Modern 档映射到材质 `SPECULAR`/`ROUGHNESS`（近似）。
- `environment` 颜色（如 `64 163 255`）是 add.env 的常量乘数 → 自定义 shader uniform `environment_color`。
- truck 灯建议两个 `SpotLight3D` 挂在车头：`spot_angle` = 原版半角（原版常量需从车辆数据确认 ❓）、`spot_range`、`spot_attenuation` 按 0..2 标定；Classic 档若用 `unshaded` 手写光照，则把灯参数改为 uniform（`spot_pos_range[]`/`spot_dir_cos[]`）逐顶点计算，见 4.5。

### 4.2 六面 DDS → Cubemap

```csharp
// 1) 扩展 TobjFile：按 entry 序列读出 6 条 path（当前只读第 1 条，TobjFile.cs:48-56）
// 2) 复用 DdsTextureFactory 的格式映射造 Image；DXT 先解压才能生成 mip
Image MakeFace(DdsImageData d) {
    var img = Image.CreateFromData(d.Width, d.Height, false, ToGodotFormat(d.Format), d.Data);
    if (img.IsCompressed()) img.Decompress();   // DXT -> RGBA8
    img.GenerateMipmaps();
    return img;
}
var faces = new Godot.Collections.Array<Image>();
foreach (var f in cubeTobj.facePaths) faces.Add(MakeFace(Cache.LoadDds(f).Image));
var cube = new Cubemap();
cube.CreateFromImages(faces);                  // 顺序 X+,X-,Y+,Y-,Z+,Z-（[G8]）
```

shader 采样：
```glsl
uniform samplerCube reflection_cube : source_color, filter_linear_mipmap;
// fragment：用世界空间反射向量采样（Cubemap 方向是全局朝向，不能用视空间向量）
vec3 wn = normalize((INV_VIEW_MATRIX * vec4(NORMAL, 0.0)).xyz);
vec3 wp = (INV_VIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;   // fragment 的 VERTEX 是视空间位置
vec3 refl = reflect(normalize(wp - CAMERA_POSITION_WORLD), wn);
vec3 env = texture(reflection_cube, refl).rgb * environment_color.rgb;
```
- 面朝向需一次标定：用 `normcube` 六张 x_pos/x_neg/... 造立方，在 6 个已知方向截图比对（❓ 是否 `-refl` 或翻转某个轴）。
- sRGB/mip：运行期 `ImageTexture`/`Cubemap` 由 `Rgba8` 创建，sRGB 转换是否生效需实测（§6）；若发白，shader 里手动 `pow(c, vec3(2.2))` 或改用 `.s3tc` 导入后的纹理格式。

### 4.3 tintadd（dst=const_color）五条路线

原版公式（`x_xxxxx_tintadd.rs` + pass2 程序）：`C = src.rgb*src.a + dst.rgb*tint.rgb`。

| 路线 | 做法 | 判定/代价 |
|------|------|-----------|
| A. 双 pass `next_pass` | pass1：`blend_mul`，`ALBEDO=tint`（dst×=tint）；pass2：`blend_add`，`ALBEDO=env*environment`，`ALPHA=primary*tex.a` | 语义最接近；每材质 2 draw call；**`next_pass` 不保证紧跟源材质**（[G11]），透明物多时可能交错 → 需用 `render_priority` 固定 |
| B. 屏幕纹理手算 | `hint_screen_texture` 读 dst，fragment 算 `final = src.a*src.rgb + tint*dst`，`ALPHA=1` 输出覆盖 | 单 pass、公式精确；但屏幕纹理在透明 pass 前只拷贝一次（[G7]），多个 tintadd 透明物互相看不到 → 叠加顺序错误；且自身被当作透明物 |
| C. 近似为 over | 把 `dst*tint` 视为 `dst*(1-alpha_eff)`，调 `ALPHA`/`ALBEDO` | 最便宜；只在 tint 接近灰度且 `tint≈1-alpha` 时观感可接受，**不是精确移植** |
| D. Compositor / RenderingServer | 后处理阶段拿深度+颜色做 per-material 混合 | 需要标记 pass，工程量大，且后处理无法知道每像素材质 → 基本不可行 |
| E. 忽略 tint | 只保留 add.env 的加法部分 | 观感偏亮/偏透明；玻璃类（100 个 `none_spec.add.env.tintadd` 材质）差异明显 |

建议：Classic 档优先 A（并给所有 tintadd 材质统一 `render_priority`），保守兜底 C；Modern 档直接用 alpha 玻璃近似。

### 4.4 zfill / zgreater / zeq / 深度偏移

| 原版 | Godot 手段 | 说明 |
|------|-----------|------|
| `zfill`（只写深度） | 无 color write mask。可拼：材质 A `render_mode depth_prepass_alpha, unshaded` + `ALPHA_SCISSOR_THRESHOLD=0` 让预通道写深度；颜色遍 `ALPHA=0`（`blend_mix` 下 src 因子 0，不改颜色） | 2 次绘制；「预通道是否按 alpha 写深度」需实测 ❓；或用独立不可见 MeshInstance3D 做深度挡板（仍会写颜色，需颜色等于背景，不可行） |
| `zeq` 投影贴花 | ①`Decal` 节点（原生投影，无自定义 shader、混合受限）；②手写 shader 投影 UV + `depth_test_default` + 深度偏移 | 原版 `bus.projection.zeq.add`（车灯光锥）建议用 Decal 的 emission 近似，或自定义 shader |
| `zgreater` | `depth_test_inverted`（丢弃更靠前的像素）语义接近但不等价；真正 greater 需 `POSITION` 手写深度或舍弃 | 只在少数 `proj0/zeq` 变体出现 |
| `polygon offset` | `POSITION` 接管裁剪空间并做 NDC 深度偏移（无斜率因子，无 API） | 见下；现有 2cm 抬升可保留作粗方案 |
| 道路线贴花 | 现有 2cm 抬升已工作，不建议为它引入新机制 | `src/roads/RoadMeshGenerator.cs:492` |

```glsl
shader_type spatial;
render_mode depth_test_default, unshaded;
uniform float depth_offset = 0.0005;   // NDC 偏移
void vertex() {
    POSITION = PROJECTION_MATRIX * VIEW_MATRIX * MODEL_MATRIX * vec4(VERTEX, 1.0);
    // Forward+ 为反向 Z（CLIP_SPACE_FAR=0，[G1]）：增大 z = 更靠近相机；符号需截图确认 ❓
    POSITION.z += depth_offset * POSITION.w;
}
```
注意：`POSITION` 一旦写入必须在所有分支写；`POSITION` 只影响裁剪，`fragment` 的 `VERTEX` 仍来自原 `VERTEX`（[G1]）。

### 4.5 逐顶点光照 vs Godot 逐像素 `light()`

- Godot 原生 `vertex_lighting` 只是"把 PBR 光照搬到顶点"，不能拿到原版固定功能的公式；`light()` 只在片元调用，不能用于顶点。
- 精确复刻路线：`render_mode unshaded`，把原版光照常量做成 uniform/global uniform，在 `vertex()` 里算好每顶点颜色，片元只做 `ALBEDO = tex * primary`。代价：Godot 场景灯光（阴影、聚光灯）不再自动参与该材质。

```glsl
shader_type spatial;
render_mode unshaded, cull_back;

uniform vec3 sun_dir_world = vec3(0.0, -0.7, -0.7);  // 光线传播方向
uniform vec3 sun_diffuse : source_color = vec3(1.0);
uniform vec3 ambient_color : source_color = vec3(0.4);
uniform vec3 spot_pos_world[2];                      // 车灯 0/1
uniform vec3 spot_dir_world[2];
uniform vec4 spot_params[2];                         // range, cos_outer, cos_inner, energy
uniform sampler2D albedo_texture : source_color;

varying vec3 v_primary;

void vertex() {
    vec3 n = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
    vec3 p = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    vec3 lit = ambient_color + sun_diffuse * max(dot(n, -normalize(sun_dir_world)), 0.0);
    for (int i = 0; i < 2; i++) {
        vec3 d = p - spot_pos_world[i];
        float dist = length(d);
        float cone = dot(normalize(d), spot_dir_world[i]);
        float spot = smoothstep(spot_params[i].y, spot_params[i].z, cone);
        float atten = clamp(1.0 - dist / spot_params[i].x, 0.0, 1.0);
        lit += sun_diffuse * spot * atten * spot_params[i].w;
    }
    v_primary = lit * COLOR.rgb;          // 顶点色（中灰 FF7F7F7F ≈ 0.5 的烘焙项）
}
void fragment() {
    ALBEDO = texture(albedo_texture, UV).rgb * v_primary * 2.0;  // 原版 2*primary*tex
}
```

取舍：Classic/对等档用该方案（观感优先），Modern 档继续用 Godot 灯光 + PBR；两档共用 `MaterialSpec`，只在 shader 选择上分叉。

### 4.6 顶点色烘焙光照 + PBR 双光照

问题：原版顶点色本身已含烘焙明暗（`FF7F7F7F` 中灰为主，部分网格有 0x3F/0x41/0x8C 等渐变），若在 Godot 里既乘顶点色又接受实时 PBR 光照，会"二次压暗"。

方案：
1. Classic/对等：`unshaded` + 顶点色 + 手写光照（4.5），顶点色只乘一次。
2. Modern：顶点色只作为 `AO`/`EMISSION` 修正项（`AO = COLOR.r`），不作为 `ALBEDO` 乘数；或提供 `use_vertex_color` 开关，默认关。
3. 数据侧：`PmgMeshBuilder` 增加 `ArrayType.Color`（Color[] 24B→16B），并保持 `MeshAccumulator` 现有通道；先只对 `PmgMeshBuilder.BuildArrayMesh`/`BuildBoundArrayMesh`/`PmgSkinnedMeshInstance` 三处生效。
4. 颜色序：PMG 的 uint 顶点色按 AARRGGBB 还是 RRGGBBAA 需一次样例比对确认 ❓（FF7F7F7F 两种序都是中灰，但 FFFFFFFF/FF000000 可区分）。

### 4.7 法线贴图前提（切线空间）

- 原版数据：`normalmap[0]` 只有 2 个材质（动物），shader 名 `bus.dif_spec.nm_offs`；当前判定逻辑（`MatMaterialFactory.cs:182-194`）不会命中，且 PMG 无 TANGENT（全部 -1）。
- Godot 侧：`NORMAL_MAP` 是切线空间；需要网格带 `TANGENT`（`Mesh.ArrayType.Tangent`，4 float/顶点）或对 `ArrayMesh` 调 `regen_normal_maps()`（[G9]）；`hint_normal`、`NORMAL_MAP_DEPTH`。
- 方案：`MaterialSpec.HasNormalMap` → `mesh.RegenNormalMaps()`（会为整个 ArrayMesh 生成，需在材质决定后做，或对含法线材质的网格单独建 mesh）；同时解析 `normalmap[i]` 时把对应 tobj 从 `Rgba8`/DXT5 解码为法线数据（`hint_normal` 不做 sRGB）。
- 前置：UV/tangent 的手性（PMG 侧 UV.y 已取反 `PmgMeshBuilder.cs:615`）会影响凹凸方向，需截图对照。

### 4.8 多 pass 与 uber-shader 取舍

- 原版：`pass_count=2` 的 63 个 rfx 基本是"光照/基础色 pass + add.env / tintadd / 第二纹理 pass"，状态可不同（pass1 over、pass2 add）。
- Godot：`next_pass` 可行但顺序不保证（[G11]）；推荐优先"单 shader 合并"：
  - add.env 是纯加法 → 合并进主 shader：`EMISSION += env*env_color`（或 `SPECULAR_LIGHT`）。
  - tintadd 需要改 dst → 只能 next_pass 或 4.3-B。
  - 第二纹理（weight/paint）→ 单 shader 内混合，天然支持。
- 只有"状态组合无法表达"时才用 `next_pass`；并给这些材质统一 `render_priority` 以减少交错。

### 4.9 每族 gdshader vs uber-shader

| 方案 | 优点 | 缺点 | 建议 |
|------|------|------|------|
| 每个效果族一个 `.gdshader`（约 20-30 个族，93 个材质名归并） | 直观、可读、编译错误定位快 | 代码重复（光照/雾/顶点色公共逻辑） | 用 `.gdshaderinc` 抽公共函数，族文件只写组合差异 |
| uber-shader + 运行时生成代码/`#define` | 变体集中、缓存好管理 | 运行期代码生成难调试；`#include` 在运行期 `Shader.SetCode` 中是否可用待验证 ❓ | 预生成变体文件（编辑器 Tool 批量写 `.gdshader`），运行时只选资源 |
| 运行时字符串拼 shader | 灵活 | 编译卡顿、错误无行号、热重载差 | 仅用于实验；正式方案不推荐 |

推荐：**公共 `.gdshaderinc` + 按族 `.gdshader`（预生成变体）**，族内用 `#define` 控制可选通道（env/vcolor/tintadd/decal/fog），由 `EffectLibrary` 选族 + 设 uniform；`MaterialSpec` 决定选哪份资源。

---

## 5. 集成架构建议

### 5.1 新增/修改的 C# 类型

| 类 | 层 | 职责 | 依赖 |
|----|----|------|------|
| `MaterialSpec`（新，`src/core/fs/`） | core，无 Godot | 从 `.mat` 解析出的纯数据：效果族、blend、depth func/write/offset、alpha ref、queue_bias、纹理槽（含 normalmap/aux/UV 缩放）、tint/tint_opacity/env_factor/specular/shininess | `MatFile`、`TobjFile` |
| `EffectFamily`（新，core） | core | `material` 名 → 族枚举（dif/dif_spec/add_env/tintadd/dif_lum/weight/paint/sign/flat/water/sky/decal/proj…）+ 状态变体位 | 字符串规则表 |
| `EffectDef`（新，core，可选） | core | 解析 `.rfx`/`.rs`（仅用于离线核对，运行时不必读） | 文本解析器 |
| `MaterialConverter`（新，`src/materials/`） | Godot | `MaterialSpec + Profile → Material`（ShaderMaterial + next_pass） | `EffectLibrary` |
| `EffectLibrary`（新，`src/materials/`） | Godot | 按族加载 `.gdshader`、缓存 `Shader`、应用 uniform、生成 next_pass 链 | `Shader` 资源 |
| `MaterialCache`（新，`src/materials/`） | Godot | 键 = `matPath`（+ profile + variant hash），值 = `Material`；LRU/上限 | `MaterialConverter` |
| `CubemapLibrary`（新，`src/textures/`） | Godot | 6 面 tobj → `Cubemap`，键 = tobjPath；含面序/翻转标定开关 | `TobjFile` 扩展、`DdsTextureFactory` |
| `TextureCache`（扩展 `DdsTextureFactory`） | Godot | `Texture2D`/`Image` 缓存、sRGB 处理、解压策略、mip 生成 | `DdsImageData` |
| `GraphicsSettings`（扩展） | Godot/core 边界 | 三档：`Classic`（固定功能对等）、`Modern`（PBR）、`Hybrid`（PBR+手写光照实验） | — |

### 5.2 对现有代码的保留/替换

- **保留**：`MatFile` 的路径/文本解析框架、`MatShaderClassifier` 的族分类思路（扩展为完整族表）、`MatMaterialFactory.Create(MatFile)` 这个入口签名（内部改为转 `MaterialSpec`）、`world_unlit/world_water/world_pbr` 现有 shader（作为 Modern 档/兜底）。
- **替换**：`CreateModern` 内部改为 "族 shader + uniform"；`CreateClassic` 的 `StandardMaterial3D` 降级为"未知族兜底"（原版绝大多数材质需要状态化 shader，`StandardMaterial3D` 表达不了）。
- **扩展**：`MatFile` 增加 `normalmapPaths`、`aux`、`queue_bias`、`alpha_ref`、`tintAddConst`；`TobjFile` 增加 6 面读取（`facePaths`/`faces`）；`DdsTextureFactory` 增加 `Cubemap` 与 sRGB 选项。
- **网格**：`PmgMeshBuilder` 输出 `ArrayType.Color`；`MaterialSpec.HasNormalMap` 时对 mesh 调 `regen_normal_maps()`；材质仍按 mesh 设置（`SurfaceSetMaterial(0, material)` 与 `MaterialOverride` 二选一，保持当前 `MaterialOverride` 也可）。
- **文档**：更新 `docs/world-pipeline.md:113-119` 的材质段（Modern/Classic 两档 → 三档+族 shader）与 `docs/parity-checklist.md:79-85`（M1-40/41/42/43/44 增加可量化对比项：太阳预设、雾色/密度、玻璃 tint、反射立方）。

### 5.3 shader 目录结构建议

```
shaders/
  include/
    common.gdshaderinc        # 常量、颜色空间、雾、顶点色、反射向量
    lighting_ff.gdshaderinc   # 手写固定功能光照（sun/spot/ambient/specular）
    blend_states.gdshaderinc  # 状态宏（BLEND_ADD/TINTADD/ZFILL 等）
  families/
    dif.gdshader              # bus.dif.*
    dif_spec_env.gdshader     # bus.dif_spec.add.env.*
    tintadd.gdshader          # bus.*.tintadd.*（配合 next_pass）
    dif_lum.gdshader          # bus.dif_lum.*
    weight.gdshader           # bus.*.weight.*
    paint.gdshader            # bus.paint.*
    sign_unlit.gdshader
    water.gdshader
    sky.gdshader              # shader_type sky（side/top 贴图）
  legacy/
    world_pbr.gdshader        # 现 Modern 档，保留
```

### 5.4 缓存键与失效

| 缓存 | 键 | 失效 |
|------|----|------|
| `MaterialCache` | `matPath + profile + variantHash` | 开发期可按 `BUSDRIVER_MATERIAL_RELOAD=1` 清空；发布期不变 |
| `EffectLibrary` shader | 族 + variant 宏集合 | 资源热重载（编辑器） |
| `CubemapLibrary` | `tobjPath` | 同上 |
| `TextureCache` | `ddsPath + sRGB + mip 策略` | 同上 |

---

## 6. 验证手段（本机确认）

| 项 | 结论/证据 |
|----|-----------|
| Godot 可执行文件 | `D:\Application\Godot_v4.6.3-stable_mono_win64\Godot_v4.6.3-stable_mono_win64.exe`（实测存在，172,998,152 字节） |
| 版本 | 实测 `--version` → `4.6.3.stable.mono.official.7d41c59c4` |
| 截图开关 | `BUS_DRIVER_DEBUG_CAPTURE=<png>`（`src/world/dev/WorldLoadTestScene.cs:52-54,83-91`）；`BUSDRIVER_CAPTURE=<png>` + `BUSDRIVER_CAPTURE_FOCUS`（`src/world/dev/MoverAnimTestScene.cs:78-92,271-272,355-360`） |
| headless 限制 | `--headless` = `--display-driver headless --audio-driver Dummy`（CLI 帮助实测）；dummy 渲染驱动下无真实渲染输出，因此截图与着色器 GPU 编译必须不带 `--headless`（该结论为推断 ❓，建议用一次截图实验确认） |
| shader 编译错误检查 | CLI 无 shader 校验开关；`--check-only` 只配合 `--script` 解析 GDScript（实测 `--help`）。建议新增 `scenes/dev/MaterialProbe.tscn`：按族铺一行一材质网格，非 headless 运行 `--quit-after 10`，收集 stderr 中的 `SHADER ERROR` / 编译日志；编辑器内也可用 `Material.inspect_native_shader_code()`（[G11]）看生成代码 |
| 建议的验收图 | 6 面 normcube 方向图 + 每个族一张 1024×576 截图，与 `sun_data`/`sky_data` 预设一一对应；用 `default_env.tres` 与 `OutdoorSceneLighting` 两种环境各跑一遍 |
| 建议的 A/B 基线 | 现有 `scenes/dev/WorldLoadTest.tscn`（BUS_DRIVER_DEBUG_CAPTURE）在改动前后各截一张同机位图，做像素 diff |

---

## 7. 未解问题（需要后续专项）

1. **sRGB**：运行期 `ImageTexture`/`Cubemap`（`Image.Format.Rgba8`/`Dxt5`）在 `source_color` 下的实际采样是否做 sRGB→linear；不做则所有 DDS 颜色会偏亮，需统一转换策略（❓ 实测）。
2. **tintadd const_color 来源**：`tint`(rgb) 与 `tint_opacity`(alpha) 如何合成 blend constant；需要用 `none_spec.add.env.tintadd` 的 100 个材质做数值/截图反推（❓）。
3. **`weight` 族双纹理通道语义**：`lerp(primary.a, tex[1], tex[0])` 中 tex0 是遮罩还是颜色、`aux[i]` 的 UV 缩放作用顺序，需结合 123 个 weight 材质逐一采样验证（❓）。
4. **六面立方朝向**：SCS 的 `x_pos/x_neg/...` 与 Godot `X+,X-,Y+,Y-,Z+,Z-` 的轴/手性对应关系，需用可辨识贴图截图标定（❓）。
5. **原版 truck 灯常量**：range/angle/衰减/颜色来自车辆数据还是效果定义，本任务未覆盖（❓，建议在车辆/效果专项中补齐）。
6. **`zfill` 的 `depth_prepass_alpha` 拼法**是否真能"只写深度不写颜色"（取决于 Forward+ 预通道实现，❓ 实测）。
7. **`add`/`mult` 的 Godot 精确混合因子**未在文档写明（仅"Additive/Multiplicative"），需一次离屏测试确认（❓）。
8. **`next_pass` 排序**：同一对象两个 pass 在透明物之间是否会被打散；需要多玻璃重叠场景实测后决定是否改用单 shader 合并（❓）。
9. **太阳方向符号**：`sun_data.def` 的方向向量是"光线方向"还是"太阳位置方向"，影响 `Basis.LookingAt` 是否需要取反（❓）。

---

*（本文 300-500 行范围内；后续任务可把 §3 矩阵拆成可勾选的验收用例塞进 `parity-checklist.md`。）*
