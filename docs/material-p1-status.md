# P1 材质适配实现状态（色彩标定 + 混合/多纹理）

> 版本说明（2026-10-24）：当前工程已升级为 Godot 4.8 beta1 / .NET 10；下文 Godot 4.6.3 的色彩/雾标定保留为历史基线，不能据此认定 4.8 的默认参数和渲染结果完全相同。

> 承接 [`material-p0-status.md`](material-p0-status.md)：P0 首批 11 个 shader 与数据/环境管线已上线。
> 本轮（P1 第一批）交付：**色彩/雾标定 + 5 个新 shader + Converter P1 映射**。
> 截图与标定原始数据在 `artifacts/material-p1/`（gitignore，含原版贴图，不提交）。

---

## 1. 结果摘要（实测）

| 指标 | 结果 |
|---|---|
| 构建 | `dotnet build "Bus Driver.csproj"` — 0 错误 |
| 无头回归 | `FsSmokeRunner OK`，exit 0 |
| 材质分类 | 3550/3550 解析；3548 已知族（99.94%，Unknown 仍是 2 个 `bus.none` 0-pass） |
| 新分类统计 | Two-texture **146**（全部 VertexAlpha）· AlphaSmooth **14** · UnlitLight **1** |
| MaterialProbe | **30 个材质 / 0 fallback**，当时 16 个族 shader 全部编译（现 `shaders/materials/` 共 20 个 `.gdshader`；`MaterialFamily` 15 个值 = 14 族 + `Unknown`），无 `SHADER ERROR` |
| WorldLoadTest 城市（P1） | **599 个 shader 材质 / 0 fallback**，无 DDS/shader 错误 |
| WorldLoadTest 城市（夜间 sun8/sky08） | 599 / 0 fallback；夜景仍偏暗（路灯/光池属后续，见 §5） |
| 色彩管线 | 运行期 `ImageTexture` + `source_color` **实测正确 sRGB→linear**（见 §2） |
| 雾 | `FogDensityScale` 由 1.45 校准为 **0.83**（半雾距离匹配原版 555 m，见 §2） |

新增 shader：

```
shaders/materials/pbr_weight2.gdshader             # 146 个 weight/over/mask 材质的双/三纹理混合
shaders/materials/pbr_decal_add.gdshader           # 受光加色贴花（光池/灯光叠加）
shaders/materials/pbr_decal_mult.gdshader          # 受光乘法贴花
shaders/materials/pbr_surface_alphablend.gdshader  # 通用透明受光面（asmooth pass2 等）
shaders/materials/unlit_light.gdshader             # 光锥乘色（原版 2·src·dst）
shaders/materials/env_reflection_add.gdshader      # P1e：opac/玻璃的 pass2 加法立方环境反射
shaders/materials/pbr_surface_env_alphablend.gdshader  # P1f：透明受光 env（tintadd/over 单 pass，85 个材质）
```

---

## 2. 色彩/雾标定结论（Godot 4.6.3 / Vulkan / Forward+ / RTX 5070 Ti）

标定场景：`scenes/dev/ColorCalibration.tscn` + `src/world/dev/ColorCalibrationScene.cs`（`%TEMP%/calib-*.log` 原始输出已复制到 `artifacts/material-p1/calibration.log`）。

### 2.1 sRGB / 运行期纹理

| 路径 | 输入 0.251 | 输入 0.502 | 输入 0.753 | 结论 |
|---|---|---|---|---|
| 自定义 shader，sampler `source_color` | 屏幕 0.251 | 0.502 | 0.753 | ✅ 做了 sRGB→linear（decode） |
| 自定义 shader，普通 sampler | 0.537 | 0.737 | 0.882 | passthrough（linear 值当 sRGB 显示） |
| `StandardMaterial3D.AlbedoTexture` | 0.251 | 0.502 | 0.753 | decode |

**结论**：运行期 `ImageTexture`（`Image.Format.Rgba8`）配合 `source_color` **无需 CPU sRGB 转换**，现有 DDS 颜色纹理路径正确。
**但**：`albedo_tint` / `tint_color` 这类"线性乘子"若带 `source_color` 会被 Godot 当 sRGB 颜色转换（例：0.18→linear 0.027），导致玻璃 tint/材质 diffuse 偏暗。本轮已把 **16 个 shader 的 `albedo_tint`、`glass_tint` 的 `tint_color` 去掉 `source_color`**（纹理仍保留）。

补充（同批标定/审计）：
- `StandardMaterial3D.AlbedoColor` **也按 sRGB 上传**（字面 0.18 → 线性 0.0272）。所有走 `StandardMaterial3D` 的设色（Classic profile 的 `diffuse`、无 shader 兜底灰）已改为 `.LinearToSrgb()` 预编码，保持"线性乘子"语义。
- 6 面 `legacy_reflection`（`samplerCube`）补 `source_color`（原版环境立方是颜色贴图；之前缺 hint 会偏亮，仅 legacy 开关开启时可见）。

### 2.2 光照能量 / tonemap 线性度

- Linear tonemap + exposure 1：`sun0` 下 0.18/0.5/0.8 反照率实测 `direct_ratio = 0.999 / 0.994 / 1.002` → **`light_energy = peak/255` 映射线性正确**；Godot 直射 = `albedo × N·L × energy`（无额外 1/π）。
- AgX（默认）：真实 18%/50%/80% 反照率屏幕值 = **0.509 / 0.721 / 0.796**（sRGB）；相对线性目标 0.461/0.735/0.906，18% 略亮、80% 被压暗约 12% → 高光压缩/发灰的一部分来源。
  - 根因：Godot 4.6 AgX 白点是 **`TonemapAgxWhite=16.29`**（默认），"OutdoorSceneLighting" 里的 `TonemapWhite=1.45` 对 AgX **无效**；显式 `TonemapAgxWhite=1.45` 后 80% 恢复到 0.842（仍 filmic）。
  - 决策：默认保留 AgX 标准（16.29，现代观感 + 高光抗 clip）；需要更亮的高光/更接近线性时用 `BUSDRIVER_AGX_WHITE=1.45` 覆盖。
- sun12（overbright 409）Linear 下 80% 会 clip 到 1.0，AgX 能保住高光但压平对比。
- 标定/对比开关：`BUSDRIVER_TONEMAP=linear`（关 AgX + exposure=1）、`BUSDRIVER_EXPOSURE=<f>`、`BUSDRIVER_AGX_WHITE=<f>`。

### 2.3 雾曲线

| d (m) | 原版 `1-exp(-(ρd)²)` (ρ=0.0015) | Godot scale=1.45（旧） | Godot scale=0.83（新） |
|---:|---:|---:|---:|
| 50 | 0.006 | 0.103 | 0.061 |
| 200 | 0.086 | 0.353 | 0.221 |
| 555 | 0.500 | 0.701 | **0.500** |
| 800 | 0.763 | 0.825 | 0.632 |
| 1200 | 0.961 | 0.927 | 0.777 |

- Godot 指数雾实测公式 = `1-exp(-density_g·d)`（拟合比 1.006），与原版 exp² 无法同形。
- **旧值 1.45 在 200 m 处雾 0.35（原版 0.086）**，是此前场景"发灰/太雾"的主因；已改为 **0.83**（以半雾距离 555 m 为判据）；更重视近景可用 0.66（rms-opt 50–800 m），更重视远景可用 1.2（match 800 m）。
- 精确 exp² 仍需 shader `FOG` 覆写（P2），本轮不做。

---

## 3. P1 交付明细

### 3.1 核心数据层（`src/core/fs/MaterialSpec.cs`）

- `MaterialFamily.UnlitLight`（`bus.light.*`，乘法光锥）。
- `MaterialClassification/MaterialSpec` 新增：`TwoTexture`、`MultiTexture`（`None/VertexAlpha/OverAlpha/MaskAlpha`）、`AlphaSmooth`、`MaskTobj`、`MaskTexturePath`。
- 双纹理槽解析：`weight/over` → over=`texture[1]`；`mask` → mask=`texture[1]`、over=`texture[2]`。
- 分类：`*weight*` 且双 dif token → VertexAlpha；`dif_over_dif*` → OverAlpha；`*mask*` 双 dif token → MaskAlpha；`bus.light.*` → UnlitLight。

### 3.2 Converter（`src/materials/MaterialConverter.cs`）

- `SelectShader` 新增（不破坏 P0 优先级）：`pbr_weight2` → `unlit_light` → 受光族 decal `Add`/`Multiply` → `pbr_decal_add`/`pbr_decal_mult`。
- weight2：`multi_texture_mode` 0/1/2；`over_texture`/`mask_texture` + `use_*` 标志。
- asmooth 两 pass：pass1 `pbr_surface_cutout`（scissor 0.9，写深度）+ `NextPass` `pbr_surface_alphablend`（复制公共 uniform，scissor 0.05）；任一 shader 缺失则保持单 pass 并告警。
- **decal add/mult 仅限受光 surface 族**：`dry.*.add`（路灯光晕）保持 P0 的 unlit 映射，避免回归。

### 3.3 Shader 侧修正（重要）

- 实测 `ALPHA_SCISSOR_THRESHOLD` 是 **shader 级静态开关**：写在任何分支即启用、未赋值分支阈值默认 1.0，且**强制不透明管线、使 blend_mix 失效**。因此 `pbr_surface_alphablend` 的 alpha test 改用 `if (use_alpha_cutout && ALPHA < alpha_scissor) discard;`（语义等价、保留透明混合）；契约 §2 已补充说明。P0 的 `pbr_surface_cutout`/`unlit_vcol_tex`（unconditional scissor）与 `pbr_emissive`（conditional，但非 cutout 材质 ALPHA=1）不受影响。
- `pbr_weight2` 的 over 纹理目前复用 `uv`（含 planar 模式）；原版 `tg1` 第二套 UV 尚未接入（见 §5）。

### 3.4 环境/工具

- `EnvironmentLighting`：`FogDensityScale 1.45→0.83`；新增 `BUSDRIVER_TONEMAP=linear` / `BUSDRIVER_EXPOSURE` / `BUSDRIVER_AGX_WHITE` 标定开关。
- `MaterialProbe`：新增 8 个 P1 代表材质（Weight2×2、AlphaSmooth×2、Projection×2、UnlitLight、Opac），网格布局改为 6 列 × 5 行；日志打印 `NextPass` shader，便于验证 asmooth 两 pass。
- `tools/BusDriver.MaterialCheck`：报告新增 Two-texture / Multi-texture modes / Alpha-smooth / Unlit light 统计。
- 新 shader/场景的 `.uid` 已由 Godot 编辑器导入生成（随源码提交）。

### 3.5 P1e：最后两族多 pass（窗/玻璃/透明环境反射）

现代路径（arb2）实测只有 4 个 2-pass 效果；其中 asmooth 已在 P1 完成，本轮补齐剩余两族：

| 效果 | 材质数 | pass1 | pass2 |
|---|---:|---|---|
| `bus.dif_opac.add.env` | 9 | `pbr_surface_alphablend`（`albedo_tint = Diffuse×Tint`，`.a=TintOpacity`，over 混合） | `env_reflection_add`（加法立方反射） |
| `bus.none_spec.add.env.tintadd`（Glass，含 wos） | 103 | `glass_tint`（tint+alpha；pass1 保留材质 PBR 受光高光，反射交给 pass2） | `env_reflection_add`（加法立方反射） |

- `env_reflection_add`：`blend_add, depth_draw_never, unshaded, cull_back, fog_disabled`；`R=reflect(-V,N)` 转 world，`fresnel=pow(1-N·V,4)*0.85+0.04`，`ALBEDO=cube·env_tint·fresnel`。立方来自 `MaterialSpec.ReflectionTobj`（`CubemapLibrary.Get`），`env_tint` 来自 `sun.environment/255 × mat.env_factor`。
- **2026-10-22 修正（车窗发白）**：原版 pass2 的 `S = v.specular` 是顶点着色器算出的**受光镜面高光**（`arb2_2.vp`：`LIT` 得 `pow(N·H, shininess)` 再乘 `sun.specular`），**不是材质常量**。此前把 `.mat specular`（车窗常见 `{1,1,1}`）当常量加进 pass2，等于整片玻璃每像素 +≈1.0 线性白光，tonemap 后发灰白、pass1 的 tint 被冲掉（remark 侧窗 A/B：平均 RGB `(152,153,153)` → `(55,60,59)`）。现 pass2 只保留环境项，受光高光由 pass1 的 PBR `SPECULAR` 承担（pass1 不再清零 `specular_amount`）。
- 无 `ReflectionTobj`/非 cube/立方创建失败时保持单 pass + `WarnOnce`；目标 112 个材质全部有 cube（`vehicle_reflection.tobj`/`generic_reflection.tobj`）。
- 验证：MaterialProbe 30 items / **0 fallback**，日志出现 `Glass -> glass_tint + env_reflection_add`、`Opac -> pbr_surface_alphablend + env_reflection_add`，无 `SHADER ERROR`；证据 `artifacts/material-p1e/`。
- 未覆盖：`tintadd` 的 `dst=const_color` 精确混合语义、pass2 的 `ALPHA/雾`（当前 `ALPHA=1`、`fog_disabled`）、legacy 立方六面朝向/Fresnel 标定仍属近似；`dif_spec.add.env.tintadd`(66)/`wos`(9)/`building.add.env.night` 等其它变体仍走单 pass 映射。

### 3.6 P1f：weight2 的 tg1 第二套 UV（over 层平面投影）

- 原版 `bus.dif.weight.dif.tg1` / `bus.dif_spec.weight.*.tg1` 等 142 个双纹理材质：base 用网格 UV，**over 层用 object-space 平面投影**（`arb2_tg1.vp`：`texcoord[1] = DP4(vertex.position, texgen_1.gen_x/gen_y)`，gen 为 float4，由 `.mat aux[1]` 的 `{s,s}` 决定）。
- 实现：
  - `MaterialSpec` 新增 `Tg0`/`Tg1`（按效果名 token；`PlanarUv = Tg0||Tg1` 保持兼容）与 `OverUvScale`（`aux[1]` → 回退 `aux[0]` → `(1,1)`）。
  - `pbr_weight2` 新增 `over_use_planar_uv` / `over_uv_scale` 与 `local_pos = VERTEX`：`uv_over = local_pos.xz / max(over_uv_scale,1e-4)`；base 的 tg0 仍用 P0 的 `world_pos.xz / aux[0]`（受 `GraphicsSettings.UsePlanarUv` 控制）。
  - Converter：weight2 的 base 只在 `Tg0` 开平面 UV；`Tg1` 时 over 开平面 UV（不受全局开关控制——over 没有自己的网格 UV）。
- 数据统计：**tg0=42、tg1=142、weight2_tg1=142**（`tg0+tg1` 同时出现=0）；aux[1] 分布 10×10×59、7×7×42、5×5×19、20×20×9、缺失 13（回退 1 m）。
- 近似：只取 XZ、无旋转/平移（原版 gen 矩阵未逐材质还原）；over 用 local（贴近原版）而 base tg0 用 world；曲面/斜坡会拉伸、x=0/z=0 有接缝；mask 层仍用 base UV。
- 验证：构建 0 错误、Smoke PASS、MaterialProbe 30/0、无 SHADER ERROR（两个 Weight2 项仍走 `pbr_weight2`）；MaterialCheck 3550/3550、unknown=2 不变。

### 3.7 P1f：透明受光 env 族（单 pass tintadd/over，85 个材质）

- 审计：`bus.dif_spec.add.env.tintadd`(66) / `wos...tintadd`(9) / `bus.dif_spec.add.env.over`(9) / `wos...over`(1) 在原版都是**单 pass 透明受光 env**（`.rs` depth.write=false，blend over/tintadd），此前被映射到 `pbr_decal_over`（无 env、无 tint 语义）。66+9 个 tintadd 的 base 贴图在数据里 66/66、9/9 缺失且 0 模型引用；4/9 个 over 材质被 `vehicle/driveable/generic1` 引用。
- 新增 `MaterialFamily.SurfaceEnvAlpha`（`add.env` + 非 decal + Blend=Over/TintAdd）与 `pbr_surface_env_alphablend.gdshader`：`blend_mix, depth_draw_never`；受光 PBR + legacy 立方反射（有 cube 才启用），tintadd 的 albedo = Diffuse×Tint、over 不乘 tint；`ALPHA = tex.a`；`SPECULAR/EMISSION` 折入 tex.a 以匹配原版 `α·(tex.a·S + f·tex.a·env)`；`tint_opacity` 未写时不当透明度。
- 数据/回归：`SurfaceEnv 1385→1300`、`SurfaceEnvAlpha 0→85`，Glass 103 / DecalOver 42 / Surface 613 等不变；MaterialCheck 3550/3550、unknown=2。证据不足的变体（`bus.dif_spec.tintadd` 1、`add.env_nofresnel` 1）保持原映射；`building.add.env.night` 经 `.rfx` 确认是 `dif_lum` 不透明自发光，保持 `pbr_emissive`。
- 验证：构建 0 错误、Smoke PASS；MaterialProbe 30 items / 0 fallback / 无 SHADER ERROR（新族专项临时 32 items 截图确认）；WorldLoadTest 白昼/夜景改前改后像素差分 max 2/255（白昼）、9/255（夜景，>2 级仅 0.023%），无玻璃/建筑变黑或漏光。
- 风险：tintadd 的 `dst=const_color` 语义用"albedo×tint"近似（66+9 当前 0 引用/底图缺失）；有 cube 时 legacy 立方 + Godot PBR 反射可能双重环境；fresnel 沿用 P1e 的 pow4 近似。

### 3.8 数据 Quirk：交叉路口标线 decal 的黑色顶点色（pbr_decal_over）

- **现象**：部分路口（如 origin 4174，`/prefab/cross/city4x9oneway.pmd`）的斑马线/宽标线呈黑灰色，手动关掉 `use_vertex_color` 才变白。
- **根因**（`BUSDRIVER_DEBUG_MESH_AT="1490,-3,-1043,18"` 实测）：prefab 内 `vis 3` 网格的 material = `/material/road/line_white_cross.mat`（效果 `bus.dif.a.decal.over` → `pbr_decal_over`），其 **COLOR0 = 0xFF000000（RGB 黑、alpha=255）**，而普通 prefab 网格是 `0xFF7F7F7F`（×2≈1 中性）。`pbr_decal_over` 按契约计算 `ALBEDO = tex·tint·clamp(COLOR0·2)`，黑色顶点色把白色标线纹理乘成黑色。
- **范围**：全库 567 个 PMG / 2450 网格中，**77 个网格**顶点色统一为 0xFF000000；其中 **32 个**是 prefab crossing 的 `line_white_cross`/`line_white_wide` decal 网格（材质均为 decal-over），其余（招牌、车辆饰条、树影等）是刻意黑色部件，**不能全局改白**。
- **修复**（`src/loaders/PmgMeshBuilder.cs`）：仅当 **材质效果名含 `decal.over`** 且网格所有顶点色为「RGB=0、alpha≥128」时，视为"未着色标记"，把该网格顶点色替换为白色再建网格；其余黑色部件不受影响。新增 `BuildReport.DecalVertexColorFixups` 计数。
- **验证**：同一机位修复前后截图 `artifacts/material-p1f/intersection4174-before.png` / `-after.png`（斑马线恢复为白色）；构建 0 错误、Smoke PASS、MaterialProbe 30/0、无 SHADER ERROR。
- **注意**：原版 shader 也乘 COLOR0，这个黑值是出货数据的"未着色"约定；若以后 mod 用 decal-over 材质做真正的黑色贴花，会被这条规则改白，需按材质名/参数再加白名单。

### 3.9 P1g：建筑/道具的高光与环境反射改用 tex.a 遮罩（对齐原版）

- **问题**：原版 `bus.dif_spec` / `bus.dif_spec.add.env` 的高光与环境反射都乘 base 贴图 alpha（`tex.a·S`、`env·tex.a·cube`；三纹理 `dif_mask.add.spec.add.env` 用 texture[1].a）。因此建筑的玻璃/金属区按 alpha 遮罩单独反光。此前 `pbr_surface`/`pbr_surface_env` 只用材质的标量 specular/roughness，纹理 alpha 完全忽略，整栋建筑立面反射一致。
- **数据证据**：抽样建筑贴图 `newyork2_base1.dds` 512²：alpha 唯一值 245、32.2% 为 0、67.8% 为部分值（max 244）；`newyork2_top2d.dds` 256×128：48.3% 为 0。说明 alpha 是反射/玻璃遮罩而非透明度。
- **实现**：`GraphicsSettings.AlphaSpecularMask`（默认 true，`BUSDRIVER_ALPHA_SPEC_MASK=0` 关闭 A/B）；Converter 对 `Surface`/`SurfaceEnv` 设 `use_specular_mask`，三纹理 SurfaceEnv 额外 `use_gloss_specular_mask`；`pbr_surface` 改为 `SPECULAR = specular_amount·tex.a`；`pbr_surface_env` 用 `spec_mask` 同时驱动 `SPECULAR`、遮罩区 `ROUGHNESS→min(roughness,0.08)` 与 legacy 立方反射。
- **A/B 验证**：同一机位（1200,9,-1300→900,2,-1800，sun0/sky00 hybrid）开/关 mask 的像素差分：**236,323 像素 >8 级**（约 11.4%），max 33，变化集中在建筑立面/窗户（`artifacts/alpha-spec-mask/building-diff-x8.png`），路面基本不变；两端渲染均 724 shader / 0 fallback。
- **未覆盖**：`pbr_surface_cutout`（`dif_spec.a`）暂未加遮罩；`SurfaceEnvAlpha`/透明族不适用；若某些材质 alpha 并非反射遮罩（如 paint 的漆面遮罩被复用为高光遮罩），可用 `BUSDRIVER_ALPHA_SPEC_MASK=0` 回退。

### 3.10 `dif_lum.add` 加色自发光（2026-10-22，激活车站地面牌发黑）

- **现象**：RouteDriveTest 里即将到达车站的"激活停车区域"（橙色半透明发光面，`ground_sign_road_active.pmd` 两侧竖向网格）显示为整块黑色，见修复前截图 `artifacts/material-p1f/stop-plate-before.png`。
- **根因**：该网格材质 `/automat/45/9793ba.mat` 是 `bus.dif_lum.add.fx`（贴图 `signs_01a`）。原版混合状态为 `x_xxxxx_add.rs` 的 `depth{write:false}` + `blend(src_alpha, one)`：贴图 α=0 的黑色底不贡献颜色。移植把 `dif_lum` 一律映射到不透明 `pbr_emissive`（`depth_draw_opaque`），于是 α=0 的黑底被画成**不透明黑面**，遮住后面路面/停车区（`signs_01a` 平均 α≈34/255，仅 8.3% 像素 α>128，黑底占绝大部分）。
- **修复**：新增 `shaders/materials/pbr_emissive_add.gdshader`（受光 PBR + `blend_add, depth_draw_never`；`lum`/`ALBEDO`/`EMISSION` 与 §3.2 一致，`ALPHA = tex.a * albedo_tint.a * va`），`MaterialConverter.SelectShader` 的 `Emissive` 分支按 `Blend == Add` 选 `pbr_emissive_add`，其余（无混合/over）仍用 `pbr_emissive`。
- **A/B 验证**（RouteDriveTest 后视同机位 POS `1050,3,532` → TARGET `1052,1,558`，前后各 240 帧）：此前 90,146 px 纯黑（该视图黑像素占 4.49%、最大连通块 bbox `(0,704)-(512,1036)`）在修复后黑像素占比 0.16%、黑块消失；这些像素平均 RGB 由纯黑变为 **`(132.7, 102.4, 93.3)` 暖橙**，裁剪对照 `artifacts/material-p1f/stop-plate-before.png` / `stop-plate-after.png`，拼接对照 `artifacts/material-p1f/stop-plate-before-after.png`。构建 0 错误、无 `SHADER ERROR`（加载 shader 数 14→15）。
- **影响面**：全库 `bus.dif_lum.add` 材质 5 个 + `bus.dif_lum.a.add` 1 个（`43/d493c6`、`45/9793ba`、`6c/68e516`、`9d/eff986`、`b2/31115c`、`13/d1d7e1`），此前都可能在自身尺寸范围内画出黑底遮挡（灯箱/地面牌等）。
- **2026-10-23 追加（"太淡"反馈）**：`airport1` 白天实测激活停车区/站牌发光面比原版偏暗、发灰。根因二连：① `pbr_emissive_add` 的 `lum` 乘了 `night_blend`，而 `EnvironmentLighting` 对 `sun.night=false` 置 0 —— 白天自发光掩码被整个关掉，只剩受光贴图，故"太淡"；原版 `dif_lum.add` 没有昼夜门控（掩码区任何时段都输出贴图原色）。② 受光族顶点色被 `clamp(COLOR.rgb·gain, 0, 1)` 钳位，丢掉原版 `2·D·tex` 的 HDR 加色亮度（白顶点在原版是 2.0，钳到 1 直接减半，Bloom 也消失）。修复：`pbr_emissive_add` 不再乘 `night_blend`；`pbr_emissive_add` 与 `pbr_decal_add` 的 `vcol` 去掉钳位。A/B（RouteDriveTest 同机位 POS `1050,3.0,532` → TARGET `1052,1.0,558`）：站亭霓虹/站牌发光面区域 25,314 px 变化（bbox `(223,372)-(895,560)`），平均 RGB `(146.7,116.4,102.7)` → `(167.7,129.3,113.7)`，发光面回到白天也亮橙；无 `SHADER ERROR`。`docs/material-shader-contract.md` §3.2 同步。
- **2026-10-23 再追加（顶点色误乘自发光）**：用户关闭 `GraphicsSettings.UseVertexColor` 后停车区明显变亮，由此定位到 `pbr_emissive(_add)` 把 `vcol` 也乘进了 `EMISSION`。实测 `ground_sign_road_active.pmg` 的 3 个 mesh：地面四边形（4 顶点，`COLOR0=0xFF7F7F7F`，`signs_02a`）+ 两侧「STOP POLICE」灯箱长条（各 458 顶点，UV `y∈[0.437,0.562]` 正是 `signs_01a` 的橙红横幅行，`COLOR0=0xFF000000` 全黑）。原版 `dif_lum/arb2.fp` 的自发光分支是 `R0.xyz = mix(2·D·tex + S, tex, tex.a)`——掩码区直接输出贴图原色，`COLOR0` 只乘受光项与 α；我们乘成黑后灯箱完全不发光（正是用户看到的“太淡/发灰”）。修复：`pbr_emissive` / `pbr_emissive_add` 的 `EMISSION` 去掉 `vcol`，`emission_gain` 由 2 改 1（原版 2× 只作用于受光项）。同机位（`POS 1058.5,1.7,549 → TARGET 1058.5,0.2,533`）A/B：停车区暖色像素占比 2.92%→4.76%、明亮橙 0.82%→1.76%，变化像素平均 RGB 由 `(113,91,87)` 变 `(177,118,100)`，地面出现原版的橙红「STOP」横幅。

---

## 4. 验证证据（`artifacts/material-p1/`）

| 文件 | 内容 |
|---|---|
| `material-probe-p1.png` | 30 个代表材质（当时 16 个 shader + P1 新族；现 `shaders/materials/` 共 20 个 `.gdshader`），0 fallback；Weight2 双纹理、AlphaSmooth 两 pass、UnlitLight 均走新 shader |
| `world-city-day-calibrated.png` | 城市白昼 + sun0/sky00 + 校准后雾（0.83）：599 shader 材质 / 0 fallback，道路标线/建筑窗/植被清晰，不再整体发灰 |
| `world-city-night.png` | 夜间 sun8/sky08 同机位：自发光招牌可见，整体仍偏暗（路灯/地面光池未实现） |
| `calib-lit-sun0-agx.png`、`calib-fog-800m.png` | 标定场景截图（受光灰卡 / 800 m 雾因子） |
| `calibration.log` | 标定原始 CALIB 数据 |

验证命令：

```powershell
dotnet build "Bus Driver.csproj" -v:q
dotnet run --project tools/BusDriver.Smoke -c Release
# 标定
& '...Godot..._console.exe' --path . scenes/dev/ColorCalibration.tscn
# 材质矩阵
$env:BUSDRIVER_PROBE_CAPTURE="$env:TEMP\probe.png"
& '...Godot..._console.exe' --path . scenes/dev/MaterialProbe.tscn
# 城市（数据驱动光照 + 校准雾）
$env:BUSDRIVER_LIGHTING="1"; $env:BUS_DRIVER_DEBUG_CAPTURE="$env:TEMP\map.png"
$env:BUS_DRIVER_DEBUG_CAMERA_POS="1700,45,-700"; $env:BUS_DRIVER_DEBUG_CAMERA_TARGET="1500,5,-850"
& '...Godot..._console.exe' --path . scenes/dev/WorldLoadTest.tscn
```

---

## 5. 已知缺口（下一批）

1. ~~夜景路灯/地面光池~~ **已完成**：路灯按模型 `flare.lamp*` locator 挂真实 `OmniLight3D` + 原版 flare 光晕，玩家巴士有前大灯/尾灯，见 [night-lighting-status.md](night-lighting-status.md)。
2. ~~多 pass 剩余族~~ **已完成（P1e）**：`dif_opac.add.env`（9）+ Glass `none_spec.add.env.tintadd`（103）已按原版两 pass 拆分（见 §3.5）；剩余近似只有 `tintadd` 的 `dst=const_color` 精确混合、pass2 的 alpha/雾，以及 `dif_spec.add.env.tintadd`(66)/`building.add.env.night` 等单 pass 变体。
3. ~~weight2 第二套 UV~~ **已完成（P1f）**：over 层按原版 `arb2_tg1.vp` 的 object-space 平面投影接入（`local_pos.xz / aux[1]`），见 §3.6；剩余近似是原版 gen 矩阵的旋转/平移与轴向未逐材质还原。
4. ~~原版天空美术~~ **已完成**：三档天空 `godot`/`original`/`hybrid`（默认 hybrid = 原版天空视觉 + Godot 天空光照/反射），见 [skybox-status.md](skybox-status.md)。
5. **精确 exp² 雾**：当前是"半雾距离匹配"的指数雾近似；逐像素精确需 shader `FOG` 覆写（P2）。
6. **性能**：已做首轮帧时间基准（城市白昼 ~480 fps / 2.08 ms、夜景 ~625–681 fps，见 [performance-benchmark.md](performance-benchmark.md)）；完整驾驶场景 + 阴影 + 全地图基准、`MaterialCache` LRU 仍未做。
7. **legacy 立方反射**：开关与实现已通，六面朝向/Fresnel 仍未标定，默认关。
8. **色彩管线后续**：默认 AgX 保留（现代观感）；`A-Parity` 线性档可切换，但尚未与参考帧做像素级量测。
