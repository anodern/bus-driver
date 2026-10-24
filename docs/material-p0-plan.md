# 初期材质适配计划（重制方向 · 首批代表性 Shader）

> 定位：本项目是**重制**，不是复刻。画面上充分利用 Godot 4.8 现代渲染管线（Forward+/HDR、实时光照与阴影、SDFGI/SSAO/SSR、Sky IBL、Bloom/AgX、体积雾、Decal 等），只在少数点上保留原版可辨识的"味道"。
> 当前工程：Godot 4.8 beta1 / .NET 10（`Godot.NET.Sdk/4.8.0-beta.1`）；既有材质测量的原测试版本见对应状态报告。
> 本文给出**第一批要适配的 6 个代表性 shader**、逐一适配卡、数据/代码改动、阶段计划、验收与待标定项。
> 数据依据：`docs/material-port-research.md` 及 `docs/material-research/01-05`（原版效果/材质/着色数学与 Godot 能力矩阵）。

---

## 0. 设计原则

1. **数据驱动**：`.mat`/`.rfx`/`.rs`/`.ts` 解析成纯数据 `MaterialSpec`，C# 决定"用哪个 Godot shader + 设哪些 uniform"，不把材质写死在代码里。
2. **按效果族拆分 gdshader**：一个原版 shader program 家族 → 一个 Godot shader 文件（公共逻辑放 `.gdshaderinc`），首批 6 个。
3. **Godot 负责光和影**：方向光/聚光灯、实时阴影、SDFGI/SSAO/SSR、反射探针、Sky 环境光、Bloom、体积雾全部用引擎原生能力；只对原版特有项（水面三段色、α=亮度自发光、加色光晕、贴花状态等）写自定义逻辑。
4. **风格项可开关**：把"原版味道"做成 uniform / `StyleToggles`（如 legacy 立方反射、exp² 雾），默认走现代观感，需要时一键加强。
5. **渐进覆盖**：按"模型实际引用量"排序实现，先拿到 87% 画面覆盖，再补风格与长尾。

### 0.1 要保留 / 可升级替代的原版风格

| 原版风格点 | 处理 | 说明 |
|---|---|---|
| **水面三段式**：近处水色、远处地平线色、天空反射 + 法线扰动 | ✅ 保留（S6） | 用户点名；原始 `aux[1]` 近/远距离、`aux[2]` 水色、`aux[3]` 地平线色、水体法线图都直接复用 |
| **夜间亮窗**：贴图 α = 亮度掩码（α=1 自发光、α=0 受光） | ✅ 保留（S4） | `dif_lum` 是原版夜景的灵魂；升级为真实 EMISSION + Bloom |
| **车辆/建筑"环境色 × 立方"反射** | 🟡 保留味道（S3） | 默认改用 ReflectionProbe/Sky/SSR 真实反射；保留 `environment_tint` 与低 roughness 让车漆有原版观感，legacy cubemap 加法项做成开关 |
| **贴花/光池/阴影的加色减色** | 🟡 部分保留（S2/S5） | over/alpha 贴花保留；加色光晕用 HDR+Bloom；`sub` 阴影贴花用"黑 albedo + α=亮度"技巧近似 |
| **玻璃 tint + 反射** | 🟡 P0.5（S7） | 车窗/建筑玻璃，`tint`/`tint_opacity` 直接映射；tintadd 精确混合无法硬件还原 |
| **α 测试镂空（0.05）** | ✅ 保留 | `ALPHA_SCISSOR_THRESHOLD` 精确等价 |
| **平方指数雾** | 🟡 可选 | 现代默认用 Environment/体积雾；需要原版远景时用 `FOG` 覆写 `exp(-(density·d)²)` |
| 逐顶点光照 / 2× 过亮 + clamp | ❌ 升级替代 | 改为 PBR + HDR + Bloom/tonemap；2× 通过顶点色归一化与曝光标定吸收 |
| 固定功能混合（tintadd/zfill/zgreater/zeq） | ❌ 不追求 | 用 `next_pass`/Decal/屏幕纹理近似，或按使用量直接放弃（多数只有 1–2 个材质） |

---

## 1. 选型：初批 6 个代表性 shader

选型依据（实测扫描 `base/**/*.pmd|pmg|pmc` 的 2543 处 `.mat` 引用、879 个材质）：
**模型引用量 × 画面面积/视觉权重 × 数据可用性（贴图是否齐全）**。按原版 shader program 归并后：

| # | 原版 program 家族（含变体） | 模型引用 | 占比 | 库内材质 | 代表内容 | Godot 目标 shader |
|---|---|---:|---:|---:|---|---|
| **S1** | `bus.dif_spec`（+ `.weight`/`.weight.tg0`/`building.day`） | 802 | 31.9% | 441+42+40+24+… | 地形、道路、人行道、建筑、零件 | `pbr_surface.gdshader` |
| **S2** | `bus.dif`（+ `.a`/`.decal.over`/`.flat`/`.asmooth`/`.add`） | 746 | 29.7% | 297+53+29+… | 世界道具、道路标线/贴花（`dif.a.decal.over` 单族 251）、植被镂空 | `pbr_surface_cutout.gdshader` / `pbr_decal_over.gdshader` |
| **S3** | `bus.dif_spec.add.env`（+ `building.add.env.day` + `paint.dif_spec.add.env`） | 389 | 15.5% | 522+228+33 | **驾驶车辆主体**（58/99 车辆材质）、建筑反射 | `pbr_surface_env.gdshader` |
| **S4** | `bus.dif_lum`（+ `.a` + `building.*night` + 车轮） | 265 | 10.5% | 267+21+… | 夜间亮窗、灯箱、车窗、车轮、部分建筑 | `pbr_emissive.gdshader` |
| **S5** | `dry_vcol_tex` 族（`bus.sign` / `bus.flare` / `dry.*.decal.*` 别名） | 122 | 4.9% | 185+4+… | 招牌、加色光晕、阴影贴花 | `unlit_vcol_tex.gdshader`（3 个混合变体） |
| **S6** | `bus.water`（+ 天空/反射盒环境） | 2 材质（地形材质索引 29/30） | 风格重点 | 2 | 海/河水面（用户点名）；`sky_data` 天空 | `water.gdshader` + `sky_legacy.gdshader`（P1） |
| S7 | `bus.none_spec.add.env.tintadd`（玻璃） | 92 | 3.7% | 100 | 车窗/建筑玻璃 | `glass_tint.gdshader`（P0.5） |

累计覆盖：**S1–S4 = 87.7%**；+S5 = **92.6%**；+S7 = **96.3%**。剩余 3.7% 为两类：双纹理 `weight tg1`（70 引用，2.8%，P1 补）、`dif_opac.add.env`/`bus.none` 等长尾。

**为什么不是这些**（避免首批踩坑）：

| 不入选 | 原因 |
|---|---|
| `bus.paint.dif_mask.add.spec.add.env`（405 个材质，库内最多） | **零模型引用、基色/gloss 贴图缺失**（其他 SCS 作品遗留），不移植 |
| `bus.dif_spec.add.env.tintadd`（66）/ `wos.*`（177+）/ `eut.*` | 零引用或遗留数据，mod 提供纹理时再映射 |
| `projection`/`light`/`zfill`/`zgreater`/`zeq` | 使用量极小（合计 <10 材质），且固定功能状态在 Godot 无法精确表达，放 P2 |
| `normalmap[0]`（2 材质，动物） | PMG 无 TANGENT，性价比极低 |
| UI（272 材质） | 2D CanvasItem 管线，与本计划无关 |

---

## 2. 落地架构（P0 形态）

```
base/ 数据                                   core（无 Godot）                      Godot 渲染层
.mat/.tobj ──────► MatFile(补字段)/TobjFile(6面) ─┐
.rfx/.rs/.ts ────► EffectLibrary(仅离线/调试用)   ├─► MaterialSpec（族/变体/状态/纹理/参数）
sun_data/sky_data ─► SunDef/SkyDef ───────────────┘
                                                   ├─► MaterialConverter ─► 6 个 family gdshader
                                                   ├─► MaterialCache / TextureCache(sRGB) / CubemapLibrary
                                                   └─► EnvironmentLighting（sun/sky/fog → WorldEnvironment + DirectionalLight3D）
                                                                                │
渲染层沿用 Godot 画质：Forward+ / HDR / 实时阴影 / SDFGI / SSAO / SSR / Sky IBL / Bloom+AgX / 体积雾 / Decal
```

- 解析器留在 `src/core/`（可被 `tools/BusDriver.Smoke` 无头测试覆盖）；Godot 侧只做"数据 → 材质"。
- **不追求**保留 `.rfx` 的 10 个 technique 语义：现代路径（arb2/sm3x）已是完整语义，我们只按效果族实现一遍。
- 渲染档位：`Modern` 默认；将来 `Classic`（手写原版公式）作为可选参考渲染器，不在本计划内。

---

## 3. 逐 shader 适配卡

### S1 · `pbr_surface`：世界受光基础（地形/道路/建筑/零件）

- **原版**：`bus.dif_spec` 程序。单 `texture_base`；顶点程序算 `D = COLOR0·(sun+truck 光照)`、`S = Blinn-Phong 高光`；像素 `color = 2·D·tex + tex.a·S`，再 exp² 雾。变体：`weight`/`weight.tg0`（`aux[0]` 平面 UV 缩放）、`building.day`、`.a`（镂空）。
- **数据**：`texture[0]`、`COLOR0`（顶点色）、`specular`（2955 个材质中 58.7% 非零）、`shininess`（地面/道路几乎全是 1 → 哑光）、`aux[0]`（tg0 平铺 5×5/10×10/20×20）。
- **Godot 目标**：`shaders/materials/pbr_surface.gdshader`
  `shader_type spatial; render_mode cull_back, diffuse_burley, specular_schlick_ggx, depth_draw_opaque;`
  - `ALBEDO = tex.rgb * albedo_tint * clamp(2*COLOR.rgb, 0, 1)`
  - `ROUGHNESS = clamp(sqrt(2/(shininess+2)), 0.15, 0.95)`（shininess=1 → 0.85；100 → 0.17）
  - `SPECULAR = clamp(luminance(mat.specular), 0, 1)`；`METALLIC = 0`
  - `uv_mode` uniform：`0=网格 UV`、`1=对象空间平面 UV`（tg0 用 `aux[0]` 缩放；道路网格本身已带 UV，先用 0）
  - 直接吃 Godot 的实时阴影、SDFGI、SSAO、SSR、Sky 环境光。
- **保留**：哑光路面质感、顶点色烘焙明暗、原版参数（specular/shininess 直接换算）。
- **升级**：真实阴影/间接光/屏幕空间反射；后续可加湿滑路面（wetness 混合 albedo/roughness）、细节法线。
- **P0 范围**：不透明 + 镂空；`asmooth` 双 pass、`tg0` 的精确生成向量放 P1/标定。
- **风险**：2× 与顶点色 0.5 的抵消必须标定；`shininess` 用 `float` 解析（现状 `long.Parse` 会崩）。

### S2 · `pbr_surface_cutout` / `pbr_decal_over`：道具、贴花、植被

- **原版**：`bus.dif` 程序（`2·D·tex + S`，S 不乘 alpha）；`.a` = alpha test 0.05；`.decal` = 不写深度 + 深度偏移；`.over` = `src_alpha/one_minus_src_alpha`；`.asmooth` = 两遍 0.9/0.05；`.flat` = 法线退化为 (0,1,0)。
- **数据**：`texture[0]`；`dif.a.decal.over` 251 引用（道路标线/贴花最大来源）；`texture[0].a` 作透明度/镂空。
- **Godot 目标**：两个变体
  - `pbr_surface_cutout.gdshader`：`render_mode depth_draw_opaque, cull_back` + `ALPHA_SCISSOR_THRESHOLD=0.05` + `ALPHA=tex.a*COLOR.a`（植被/镂空贴片）。
  - `pbr_decal_over.gdshader`：`render_mode blend_mix, depth_draw_never, cull_back`，贴花用顶点沿法线微偏移（沿用现有 0.002m 思路）或 `POSITION` NDC 偏移；`render_priority = clamp(queue_bias*k, -128, 127)`；吃 Godot 光照/雾。
- **保留**：标线/贴花/植被镂空、原版 alpha 状态。
- **升级**：SSAO/实时阴影让贴花更"贴地"；P1 可对投影类贴花改用 Godot `Decal` 节点。
- **P0 范围**：cutout + over decal；`add/mult/sub/tintadd` 混合变体与 `asmooth` 双 pass 放 P1。
- **风险**：透明排序与深度冲突（同机位叠多层贴花）、`queue_bias` 到 `render_priority` 的标定。

### S3 · `pbr_surface_env`：车辆主体与建筑反射

- **原版**：`bus.dif_spec.add.env` 程序。`color = 2·D·tex + tex.a·S + f·tex.a·environment·cube(R)`；两种反射：Fresnel 族（`dif_spec.add.env`）与 gloss 图 α 族（`paint`：`mix = lerp(base, base·paint_color, base.a)`，`gloss = texture[1].a`）。驾驶车辆 99 个材质里 **58 个**是这一族。
- **数据**：`texture[0]` base、`texture[1]` 反射（`double_textured_env`）或 gloss 图（`triple_textured_env`，paint）、`paint_color`（`car_colors.def` 39 色，运行时选择）、`env_factor`（39 材质）。
- **Godot 目标**：`pbr_surface_env.gdshader`
  - PBR 主光照 + **Godot 真实反射**：`METALLIC` 小值（0~0.15）+ `ROUGHNESS` 由 shininess 得来 + `ReflectionProbe`/Sky/SSR 自动反射；车漆用低 roughness（0.1~0.2）表现清漆感。
  - 可选第二镜面波瓣（清漆层，自定义 GGX）——P1 可做，作为"Godot 画质优于原版"的展示点。
  - `style_env` 开关：`EMISSION += environment_tint * legacy_cube * mask`（保留原版"环境色×立方"味道，需 CubemapLibrary；默认关）。
- **保留**：车漆反射的方向感/冷暖（用 `environment_tint` uniform，值来自 `sun_data.environment`/255）、玻璃/车身高光。
- **升级**：真实环境反射、SSR、车漆清漆双波瓣、PBR 高光。
- **P0 范围**：不透明 + `paint_color`；legacy 立方放 P1；`.a`/decal 变体随 S2。
- **风险**：反射探针布置与性能；与 SSR 双计反射需二选一或加权；原版立方朝向标定。

### S4 · `pbr_emissive`：夜间亮窗 / 自发光

- **原版**：`bus.dif_lum`。`color = mix(2·D·tex + S, tex.rgb, tex.a)`，α 是**亮度掩码**（1=自发光、0=受光），α 同时作透明度传给混合。夜间城市、灯箱、车窗、车轮都是它。
- **数据**：`texture[0]` 的 RGB + A；`sun_data.night`/`lamps` 决定是否进入夜间状态。
- **Godot 目标**：`pbr_emissive.gdshader`
  - `ALBEDO = tex.rgb * (1 - lum)`，`EMISSION = tex.rgb * lum * emission_energy`（HDR >1 → Bloom/Glow 自然发光）
  - `ROUGHNESS = 0.85`、`METALLIC = 0`
  - `lum = tex.a`；`night_blend` uniform 控制昼夜过渡（晨昏/雨天可半开）
  - 车辆灯箱/路灯可另配少量真实 `OmniLight3D`（P1）
- **保留**：α=亮度掩码这一原版特征（夜景辨识度的关键）。
- **升级**：真实自发光 + Bloom + HDR；可选路灯真实光照。
- **P0 范围**：不透明/镂空；`.add/.over` 变体随混合模式 P1。
- **风险**：自发光亮度与 tonemap/曝光要一起标定；DDS alpha 通道在 sRGB 管线下的处理。

### S5 · `unlit_vcol_tex`：招牌 / 光晕 / 阴影贴花

- **原版**：`dry_vcol_tex` 族（别名 `bus.sign`=185 材质、`bus.flare`、`dry.*.decal.*`）。**无光照**：`color = tex × COLOR0`；`sign` 带 alpha test 0.05 + decal；`flare` 是加色（`blend_add`）；阴影是 `sub`（`Cd·(1-Cs)`）。
- **数据**：`texture[0]` + `COLOR0`；additive/sub 由 `.rs` 混合状态决定。
- **Godot 目标**：`unlit_vcol_tex.gdshader` 三个 render_mode 变体
  - `unlit_vcol_tex`：`unshaded`，`ALBEDO=tex×COLOR`，`ALPHA_SCISSOR_THRESHOLD=0.05`（招牌）。
  - `unlit_add`：`unshaded, blend_add`，`ALBEDO=tex×COLOR`（光晕；HDR+Bloom 自动变亮）。
  - `unlit_sub_shadow`：`ALBEDO=vec3(0)`, `ALPHA=源亮度`, `blend_mix` → `dst·(1-A)`（灰度源下与原版 `sub` 精确等价）。
- **保留**：招牌原图、加色光晕（Bloom 增强后更现代）、阴影贴花。
- **升级**：光晕 HDR + Bloom；招牌可加轻量 EMISSION；阴影可逐步替换为真实阴影/Decal。
- **P0 范围**：sign + flare；sub 阴影可选。
- **风险**：加色在 tonemap 下会偏色，需要按 HDR 值标定；50 个 sign 材质纹理缺失需占位策略。

### S6 · `water`（+ 天空环境）：风格样板

- **原版**：`bus.water`。顶点算光照与眼空间距离；片元：法线图解码扰动反射向量 → 采样 6 面天空反射立方 → `mix(horizon_color, near_color + cube, depthFactor)`，`depthFactor` 由视距在 `aux[1]`（近/远距离）间插值；水色 = `COLOR0·光照·water_color`；不透明。原始反射立方由 `skybox.def` 的 `water_box` 预烘焙（地平线朝向）。
- **数据**（`base/material/terrain/water/*.mat` 两个材质，由 `terrain.def` 材质索引 29/30 使用）：
  | 字段 | 含义 | ocean | river |
  |---|---|---|---|
  | `texture[1]` | 水体法线图 `/procedural/water_noise.tobj` | 同 | 同 |
  | `texture[2]` | 反射立方 `water_reflection`（运行时烘焙） | 同 | 同 |
  | `aux[0]` | UV 平铺 | 100,100 | 15,15 |
  | `aux[1]` | 近/远距离 | 100,1700 | 120,200 |
  | `aux[2]` | 水色 | 0.2,0.4,0.3 | 0.001,0.001,0.001 |
  | `aux[3]` | 地平线色 | 0.8,1.0,1.0 | 0.8,1,1 |
- **Godot 目标**：`water.gdshader`（spatial，自定义光照）
  - **不改原版骨架**：`N = normalize(tex_normal(UV*aux0 + flow*t).rgb*2-1)`；`depthFactor = smoothstep(near, far, -VERTEX.z)`；`ALBEDO = mix(water_color*lighting, horizon_color, depthFactor)` 再加反射。
  - **反射升级**：默认用 Godot Sky/ReflectionProbe（+SSR 或专用 probe）代替预烘焙立方；`style_reflection` 开关可回退到原版 `water_reflection` 立方，保留"原版水面颜色"。
  - **光照升级**：让 Godot 方向光在扰动法线上产生真实太阳高光（GGX），替代原版逐顶点 specular。
  - **动画升级**：法线 UV 滚动（`flow_speed`），可选轻微顶点波（默认 0 保持原版平静水面）。
  - **P1 可选**：屏幕空间折射/岸边深度渐隐（需要透明队列 + `hint_depth_texture`/`hint_screen_texture`，先做技术验证）；浪花/岸边泡沫与体积雾融合。
- **保留**：近处水色 → 远处地平线色的三段过渡（原版最可辨识的水面特征）、原版法线图、水面整体平静感。
- **升级**：真实太阳高光、环境反射、流动动画、体积雾、可选折射。
- **风险**：水面是**地形三角形**（材质索引 29/30），需确认 MBD 地形材质映射与渲染层级；反射源选择（Sky vs Probe vs SSR）会显著影响观感，需一组对比图定标；透明折射方案涉及排序，P0 不做。

---

## 4. 阶段计划（约 12–16 人日）

| 阶段 | 工期 | 内容 | 完成标准 |
|---|---|---|---|
| **P0-A 基础设施** | 3–4 人日 | ① `MatFile` 补字段 + `shininess` 改 float；② `TobjFile` 6 面；③ `SunDef/SkyDef` 解析；④ `MaterialSpec`/`EffectFamily`；⑤ `PmgMeshBuilder` 输出顶点色；⑥ `MaterialConverter`/`MaterialCache` 骨架 + `TextureCache`（sRGB）；⑦ `EnvironmentLighting`（sun_data/sky_data → 灯光/环境/雾）；⑧ `MaterialsProbe.tscn` + 覆盖率报表 + shader 错误收集；⑨ **灰卡色彩标定**（`sun0`/`sun12`，AgX 与 Linear 两种 tonemap） | 3550 个 `.mat` 分类成功率 ≥99%；模型引用材质 100% 映射到 6 族之一；MaterialProbe 无 SHADER ERROR；灰卡线性误差 <5% |
| **P0-B 四个受光 shader** | 4–5 人日 | S1 `pbr_surface`、S2 `cutout/decal_over`、S3 `pbr_surface_env`、S4 `pbr_emissive`；接上 Godot 光照/阴影/SDFGI/SSAO/SSR/Bloom | 模型引用覆盖 **87.7%**；同机位昼/夜两张截图；帧时间 ≤16.6ms（场景不劣化） |
| **P0-C 风格组** | 3–4 人日 | S5 `unlit_vcol_tex` 三变体；S6 `water`（含天空反射选型与对比图）；可选 `sky` 原始天空图接入（Godot Sky shader 采样原版天空 DDS，保留美术） | 水面截图（近/远三段色 + 太阳高光 + 反射）；招牌/光晕/阴影贴花正确；覆盖 **92.6%** |
| **P0-D 收口** | 2–3 人日 | S7 玻璃（92 引用）；decal `add/mult/sub` 变体；`CubemapLibrary`（legacy 立方开关）；性能优化（材质缓存/合批）；覆盖率报表 + parity-checklist 更新 | 覆盖 **96.3%**；无 shader 错误；材质缓存命中 >99%；三档风格开关可切换（Modern / +legacy env / +exp² fog） |

**工作顺序理由**：S1/S2 先上（世界面积最大、数据最全、风险最低）→ S4 让夜景先成立 → S3 让车辆主体正确（同时验证反射方案）→ 最后做水/招牌等风格项（艺术调优时间不可控，放在管线稳定后）。

---

## 5. 数据层与代码改动（P0 必做）

| 文件 | 改动 |
|---|---|
| `src/core/fs/MatFile.cs` | 补 `texture_name[i]`、`normalmap[i]`、`aux[0..3]`、`queue_bias`、`alpha_ref`、`matter`；`shininess` 改 `float.Parse`（避免 `4.0001` 崩溃） |
| `src/core/fs/TobjFile.cs` | 读 6 面记录（`type=5`）、保留 `type`/filter/address；暴露 `IsCube`/`FacePaths` |
| **新增** `src/core/fs/MaterialSpec.cs` | 纯数据：族/变体/混合/深度/alpha/排序/纹理槽/材质参数；供 core 层无头测试 |
| **新增** `src/core/fs/EffectFamily.cs` | 效果名 → 族/变体规则（去 `.fx`、别名、`wos./eut.→bus.` 前缀回退、token 归类、兜底） |
| **新增** `src/core/fs/SunSkyDefs.cs` | `SunDef`（37 条）/`SkyDef`（14 条）解析 + 查找 |
| `src/loaders/PmgMeshBuilder.cs` | `ArrayType.Color`（静态/骨骼网格两处）；法线贴图时后续再加 `regen_normal_maps()` |
| **新增** `src/materials/MaterialConverter.cs` | `MaterialSpec + Profile → Material`（族→shader、uniform 映射、next_pass、priority） |
| **新增** `src/materials/MaterialCache.cs` | 键 `matPath+profile+paintColor`；LRU 上限 |
| **新增** `src/textures/TextureCache.cs` / `CubemapLibrary.cs` | 运行期 DDS 的 sRGB 转换/缓存；6 面 `.tobj`→`Cubemap`（面向 legacy 风格开关） |
| **新增** `src/world/EnvironmentLighting.cs` | `sun_data/sky_data` → `DirectionalLight3D` + `WorldEnvironment`（雾/天空/环境光）；按任务 `sun_idx`/`sky_idx` 切换 |
| `src/materials/MatMaterialFactory.cs` | 保留入口签名，内部改为 `MaterialConverter`；旧 4 个"大锅"shader 降级为兜底 |
| `src/materials/GraphicsSettings.cs` | `Modern` 默认；新增 `StyleToggles`（legacy env / exp² fog / vertex color 模式） |
| `shaders/include/*.gdshaderinc` | `common`（色彩/雾/顶点色归一化）、`lighting`（PBR 辅助）、`env`（legacy 立方） |
| `shaders/materials/*.gdshader` | 首批：`pbr_surface`、`pbr_surface_cutout`、`pbr_decal_over`、`pbr_surface_env`、`pbr_emissive`、`unlit_vcol_tex`（3 变体）、`water`、`glass_tint` |
| `scenes/dev/MaterialProbe.tscn` + `.cs` | 每族一行/一列网格 + 顶部 20 个高频材质；非 headless 运行收集 `SHADER ERROR` + 截图 |
| `docs/parity-checklist.md` | 更新材质项（M1-40~44）为可验收条目（覆盖族、昼/夜/水截图、灰度标定） |

---

## 6. 验证与验收

1. **分类覆盖率报表**：脚本把 879 个模型引用材质（2543 处引用）映射到 6 族，要求 100% 落族；逐族统计材质数/贴图缺失数。
2. **MaterialProbe**：每族一行网格（球+平面+镂空面片），挂对应高频材质；非 headless 捕获 `SHADER ERROR`；输出带标注的截图。
3. **场景截图**（同机位、同时间）：`WorldLoadTest` 的 `BUS_DRIVER_DEBUG_CAPTURE`，白天（`sun0`）/黄昏（`sun6`）/夜（`sun8`）；水面需在 MBD 中找到材质索引 29/30 的地形区块，固定机位截图；对照参考帧做"风格点清单"勾选而非像素 diff。
4. **性能**：同机位 GPU 帧 ≤16.6ms；材质实例缓存命中 >99%；透明贴花 draw call 不显著上升；`MaterialProbe` 中 shader 变体数量 ≤20。
5. **回归**：`dotnet run --project tools/BusDriver.Smoke` 通过；`base/` 全量 3550 材质解析零异常（缺失纹理走占位）。

---

## 7. 风险与待标定（按优先级）

| # | 项 | 影响 | 处理 |
|---|---|---|---|
| 1 | 色彩管线（运行期 DDS sRGB / AgX / 曝光） | 全局发白或发灰，所有换算失效 | **P0-A 第一步做灰卡 + `sun0/sun12` 标定**；CPU 侧统一 sRGB→linear |
| 2 | 顶点色字节序 + 2× 归一化 | 整车/世界亮度差 2 倍 | 用 `FF0000`/`FFFFFFFF` 样本确认字节序；`ALBEDO*=clamp(2·COLOR)` 后标定 |
| 3 | 水面反射源（Sky / Probe / SSR / legacy cube） | 观感差异大 | P0-C 做 3 组对比图，定默认 + `style_reflection` 开关 |
| 4 | 水面是地形材质（索引 29/30），需能定位 | 无法验证 | 先做材质映射，再找地图水域截图；必要时加调试开关平铺水面 |
| 5 | `tg0`/`aux[0]` UV 语义 | 路面平铺比例错 | 先用道路网格自带 UV；与 `aux` 值 5/7/10 对照标定 |
| 6 | 贴花排序/深度冲突 | 标线闪烁 | `render_priority` + 顶点偏移；必要时改用 Decal 节点 |
| 7 | 自发光亮度 | 夜景过曝或死黑 | EMISSION 与 tonemap/曝光联调；`emission_energy` 全局校准 |
| 8 | 50 个 sign 材质纹理缺失 | 招牌错 | 占位纹理 + 缺失清单 |
| 9 | 纯 Godot 光照后原版"味道"不足 | 审美风险 | 保留 `environment_tint`、顶点色、legacy env/雾开关；用截图评审逐步加回 |

---

## 8. 后续（P1/P2 预告）

- **P1**：双纹理 `weight tg1`（70 引用）、`dif_opac.add.env` 半透明车窗、`asmooth` 两 pass、decal 的 `add/mult/sub` 变体、原始天空图 Sky shader、`CubemapLibrary` legacy 反射开关、投影光斑（`projection`）、玻璃 tintadd 精确化、湿滑路面天气。
- **P2**：`zfill/zgreater/zeq` 等固定功能状态（按材质逐一评估）、法线贴图（2 材质，需切线）、Tier B Classic 参考渲染器（A/B 验收用）、未引用遗留材质清理、`wos/eut` 兼容映射。
