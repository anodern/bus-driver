# 材质 shader 接口契约（P0–P1e）

> 本文件是 `src/materials/MaterialConverter.cs`（C#，Lead 维护）与 `shaders/materials/*.gdshader`（shader 模块）之间的**唯一接口约定**。改 uniform 名/语义必须同步改本文档与 Converter。

## 1. 文件清单

| 文件 | 原版效果族 | render_mode 要点 |
|---|---|---|
| `shaders/materials/pbr_surface.gdshader` | `bus.dif_spec`（含 weight/tg0/building.day/零件） | 不透明，PBR 受光 |
| `shaders/materials/pbr_surface_cutout.gdshader` | `bus.dif_spec`/`bus.dif` 的 `.a` 变体 | 不透明 + alpha scissor |
| `shaders/materials/pbr_surface_diffuse.gdshader` | `bus.dif`（无高光族） | 不透明，PBR 受光，specular 弱 |
| `shaders/materials/pbr_decal_over.gdshader` | `bus.dif.a.decal.over` / `.decal.over` | 半透明 over、不写深度、深度偏移 |
| `shaders/materials/pbr_surface_env.gdshader` | `bus.dif_spec.add.env` / `building.add.env.day` / `paint.*` | 不透明，PBR + 可选 legacy 立方反射 |
| `shaders/materials/pbr_emissive.gdshader` | `bus.dif_lum` / `building.*night` / 车轮 | 不透明，ALBEDO/EMISSION 拆分 |
| `shaders/materials/pbr_emissive_add.gdshader` | `bus.dif_lum` 的 `.add` 变体（夜间灯箱/地面牌发光面，6 个材质） | 受光 PBR + `blend_add`、不写深度（P1f 修正） |
| `shaders/materials/unlit_vcol_tex.gdshader` | `bus.sign`/`dry.sign` | unshaded + alpha scissor |
| `shaders/materials/unlit_add.gdshader` | `bus.flare`/`dry.*.add` | unshaded + blend_add |
| `shaders/materials/unlit_shadow_sub.gdshader` | `dry.*.decal.sub` | unshaded + blend_mix 黑 albedo |
| `shaders/materials/water.gdshader` | `bus.water` | 不透明，自定义法线 + 距离三段色 + 可选 legacy 反射 |
| `shaders/materials/glass_tint.gdshader` | `bus.none_spec.add.env.tintadd`（P0.5） | 半透明，tint 玻璃 |
| `shaders/materials/pbr_weight2.gdshader` | `dif_weight_dif` / `dif_over_dif_opac` / `dif_mask` 双/三纹理 | 受光 PBR + 顶点/over/mask alpha 混合（P1） |
| `shaders/materials/pbr_decal_add.gdshader` | 受光族 `.decal.add` | 受光 PBR + 加法贴花（P1） |
| `shaders/materials/pbr_decal_mult.gdshader` | 受光族 `.decal.mult` | 受光 PBR + 乘法贴花（P1） |
| `shaders/materials/pbr_surface_alphablend.gdshader` | `dif_opac.add.env` pass1 / asmooth pass2 | 受光 PBR + `blend_mix`（P1） |
| `shaders/materials/unlit_light.gdshader` | `bus.light.mult` 光锥 | unshaded + `blend_mul` 近似 2·src·dst（P1） |
| `shaders/materials/env_reflection_add.gdshader` | `dif_opac.add.env`/`none_spec.add.env.tintadd` pass2 | unshaded + `blend_add` 立方环境反射（P1e） |
| `shaders/materials/pbr_surface_env_alphablend.gdshader` | `dif_spec.add.env.tintadd/over` 单 pass 透明受光 env（P1f，85 个） | `blend_mix` + `depth_draw_never`，受光 + legacy 立方反射 |

所有文件放在 `shaders/materials/`；当前目标为 Godot 4.8 beta1 spatial shader，不用 `#include`（避免运行时 include 问题）。下文标注 4.6.3 的色彩标定保留其原测试环境，升级后需单独复测。

## 2. 公共 uniform（所有文件都声明；用不到的也会被 Converter 设默认值）

```glsl
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4  albedo_tint = vec4(1.0);      // 线性乘子，不要加 source_color（标定见 §5）
uniform bool  use_vertex_color = true;       // 网格必须已写 COLOR 通道
uniform float vertex_color_gain = 2.0;       // 原版 2×；dry 族=1.0
uniform bool  use_alpha_cutout = false;
uniform float alpha_scissor = 0.05;          // 原版 gequal 0.05
// alpha test：ALPHA_SCISSOR_THRESHOLD 是 shader 级静态开关（写在任何分支即启用，且强制不透明管线）；
// 需要保留 blend_mix 的材质（alphablend/decal）用 if (ALPHA < alpha_scissor) discard; 实现。
uniform bool  use_depth_bias = false;        // decal 用
uniform float depth_bias = 0.002;            // 世界空间米
uniform bool  use_planar_uv = false;         // tg0：世界 XZ 平面 UV
uniform vec2  uv_scale = vec2(1.0);          // 平面 UV 缩放（aux[0] 语义，待标定）
uniform float roughness = 0.85;
uniform float specular_amount = 0.0;         // 0..1，Godot SPECULAR
uniform float metallic = 0.0;
uniform float emission_energy = 0.0;
```

**顶点色规则**（所有受光/受色族共用）：

```glsl
vec3 vcol = use_vertex_color ? clamp(COLOR.rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);
float va  = use_vertex_color ? COLOR.a : 1.0;
ALBEDO = tex.rgb * albedo_tint.rgb * vcol;
```

**平面 UV 规则**（`use_planar_uv=true` 时）：fragment 用顶点传下来的 `world_pos.xz / uv_scale`；否则用 `UV`。

**decal 深度偏移**：vertex 中把顶点沿世界法线推 `depth_bias`（米），再转回模型空间写 `VERTEX`。

## 3. 各族专属 uniform

### 3.1 `pbr_surface_env.gdshader`
```glsl
uniform sampler2D gloss_texture : filter_linear, repeat_enable;   // 只用 .a 作反射/高光遮罩
uniform bool  use_paint = false;
uniform vec3  paint_color = vec3(1.0);        // car_colors.def 运行时选择
uniform bool  use_legacy_env = false;         // 默认 false：用 Godot 探针/Sky/SSR
uniform samplerCube legacy_reflection : filter_linear_mipmap;     // 原版 vehicle_reflection 6 面
uniform vec3  environment_tint = vec3(1.0);   // sun_data.environment/255 * env_factor
uniform float fresnel_scale = 0.5;
uniform float fresnel_bias = 0.05;
```
- 基础色：`mix(tex.rgb, tex.rgb*paint_color, use_paint ? tex.a : 0.0)`。
- legacy 模式：`EMISSION += fresnel * gloss.a * environment_tint * texture(legacy_reflection, R).rgb`，`R` 由视空间法线/视线求反射后转世界空间。
- 非 legacy 模式：不采样立方，靠 Godot 反射（roughness/specular/metallic）。

### 3.2 `pbr_emissive.gdshader`
```glsl
uniform float emission_gain = 1.0;   // 自发光分支 1×（原版 dif_lum 的 2× 只作用于受光项）
uniform float night_blend = 1.0;     // 0=全受光，1=全自发光（昼夜过渡）
```
- `lum = texture(albedo_texture, uv).a * night_blend`
- `ALBEDO = tex.rgb * albedo_tint.rgb * vcol * (1.0 - lum)`
- `EMISSION = tex.rgb * albedo_tint.rgb * lum * emission_gain`
- **`EMISSION` 不乘 `vcol`**：原版 `dif_lum/arb2.fp` 在贴图 α 掩码区直接输出贴图原色（`R0.xyz = mix(2·D·tex + S, tex, tex.a)`），`COLOR0` 只参与受光项与 α。地面牌 "STOP POLICE" 灯箱面在 PMG 里是 `COLOR0 = 0x000000`，把顶点色乘进自发光会整个乘黑——这正是用户关闭 `Use Vertex Color` 后明显变亮的原因（2026-10-23 反馈）。
- 若 `use_alpha_cutout`：`ALPHA = tex.a * va`，`ALPHA_SCISSOR_THRESHOLD = alpha_scissor`。
- `.add` 变体（`bus.dif_lum.add`）走 `pbr_emissive_add.gdshader`：`render_mode blend_add, depth_draw_never`；`ALPHA = tex.a * albedo_tint.a * va`。**该变体不乘 `night_blend`**：原版 `dif_lum.add` 没有昼夜门控，贴图 α 掩码区在任何时段都直接输出原色（`x_xxxxx_add.rs` + `dif_lum/arb2.fp`）；若白天把 `lum` 乘 0，发光面会退化成"只受光"的暗色（2026-10-23 车站停车区/发光牌"太淡"反馈）。受光族顶点色同样**不钳位**：原版 `color = 2·D·tex + S`（`D = COLOR0·light`），0x7F=0.5 代表中性 1.0，白顶点在原版是 2.0；钳到 1 会丢掉高亮贴花的 HDR 加色亮度与 Bloom。原版 `dif_lum.add` 是 `depth{write:false}` + `blend(src_alpha, one)`（`x_xxxxx_add.rs`）；若落到不透明 `pbr_emissive`，贴图 α=0 的黑底会被画成不透明黑块（2026-10-22：激活车站地面牌橙色停车区域发黑，见 `docs/material-p1-status.md` §3.10）。`.a` 变体的 alpha test 用 `if (use_alpha_cutout && ALPHA < alpha_scissor) discard;`，不能用 `ALPHA_SCISSOR_THRESHOLD`（会强制不透明管线、破坏 `blend_add`）。

### 3.3 `unlit_*.gdshader`
- `ALBEDO = tex.rgb * albedo_tint.rgb * vcol`，`ALPHA = tex.a * albedo_tint.a * va`。
- `unlit_vcol_tex`：`ALPHA_SCISSOR_THRESHOLD = alpha_scissor`（默认 0.05）。
- `unlit_add`：`render_mode unshaded, blend_add, depth_draw_never, cull_back;`（HDR 输出，靠 Bloom 发亮）。
- `unlit_shadow_sub`：`render_mode unshaded, blend_mix, depth_draw_never, cull_back; ALBEDO=vec3(0); ALPHA=clamp(luminance(tex.rgb*albedo_tint.rgb)*albedo_tint.a*va,0,1);`（灰度源下 `out = dst*(1-A)` 精确等价原版 sub）。

### 3.4 `water.gdshader`
```glsl
uniform sampler2D water_normal : hint_normal, filter_linear_mipmap, repeat_enable;
uniform vec3  water_color = vec3(0.2,0.4,0.3);
uniform vec3  horizon_color = vec3(0.8,1.0,1.0);
uniform vec2  near_far = vec2(100.0, 1700.0);
uniform vec2  water_uv_scale = vec2(100.0);
uniform float normal_strength = 1.0;
uniform float flow_speed = 0.0;          // 0=静止（保留原版平静水面）
uniform float water_roughness = 0.12;
// legacy 反射复用 3.1 的 use_legacy_env / legacy_reflection / environment_tint / fresnel_*
```
- 顶点：传 `world_pos`、`view_depth = -VERTEX.z`。
- 片元：`n2 = texture(water_normal, UV*water_uv_scale + flow).rg*2-1;  wn = normalize(vec3(n2.x*normal_strength, 1.0, n2.y*normal_strength)); NORMAL = normalize((VIEW_MATRIX*vec4(wn,0)).xyz);`
- `depth_factor = smoothstep(near_far.x, near_far.y, view_depth);`
- `ALBEDO = mix(water_color, horizon_color, depth_factor) * albedo_tint.rgb;`
- `ROUGHNESS = water_roughness; SPECULAR = 0.9; METALLIC = 0.0;`
- legacy 反射：`EMISSION += fresnel * environment_tint * texture(legacy_reflection, R).rgb * (1.0-depth_factor);`（仅 `use_legacy_env`）。
- 不透明，不读屏幕/深度纹理（P0）。

### 3.5 `glass_tint.gdshader`（P0.5）
```glsl
uniform vec4 tint_color : source_color = vec4(1.0);
uniform float tint_opacity = 0.55;
```
- `ALBEDO = tint_color.rgb * vcol; ALPHA = tint_opacity * albedo_tint.a; ROUGHNESS = 0.06; SPECULAR = specular_amount;`
- `tint_color` 是**线性乘子/颜色**（原版 tint 直接参与线性着色运算），不要加 `source_color` 提示（标定见 §5）。
- `render_mode blend_mix, depth_draw_never, cull_back;`（后续 P1 再做屏幕折射）。
- P1e 起本族挂 `env_reflection_add.gdshader` 作 `NextPass`：pass1 保留 PBR 受光高光（承担原版 pass2 的 `v.specular` 项），pass2 只加立方环境反射（Fresnel 加权）；opac 族同此约定。

### 3.6 tex.a 高光/环境反射遮罩（P1g）

原版 `bus.dif_spec` / `bus.dif_spec.add.env` 的高光与环境反射都乘 base 贴图 alpha：
`R0.w = tex.a · v.specular`、`env·tex.a·cube + tex.a·S`；`bus.dif_mask.add.spec.add.env` 的三纹理变体用 `texture[1].a` 作 spec/env 遮罩。

```glsl
// pbr_surface.gdshader
uniform bool use_specular_mask = false;
SPECULAR = specular_amount * (use_specular_mask ? tex.a : 1.0);

// pbr_surface_env.gdshader
uniform bool use_specular_mask = false;
uniform bool use_gloss_specular_mask = false;   // 三纹理族：用 gloss_texture.a；否则 base.a
float spec_mask = use_specular_mask
    ? (use_gloss_specular_mask ? texture(gloss_texture, uv).a : tex.a) : 1.0;
SPECULAR = specular_amount * spec_mask;
ROUGHNESS = use_specular_mask ? mix(roughness, min(roughness, 0.08), spec_mask) : roughness;
// legacy_env 的反射遮罩同样改用 spec_mask
```

- Converter：仅 `Surface`/`SurfaceEnv` 且 `GraphicsSettings.AlphaSpecularMask` 为真时启用（默认 true，`BUSDRIVER_ALPHA_SPEC_MASK=0` 关闭 A/B）。
- 背景：建筑 base 贴图 alpha 是玻璃/金属遮罩（实测 `newyork2_base1` 512²：alpha 唯一值 245、32.2% 为 0、67.8% 部分值；`newyork2_top2d` 48.3% 为 0），不乘 alpha 会让整个立面得到统一高光/反射。
- 未覆盖：`pbr_surface_cutout`（`dif_spec.a`）暂未加遮罩；`SurfaceEnvAlpha`/透明族不适用。

## 4. P1 扩展（第二批）

> 目标：补齐 P0 未覆盖的 **多纹理 weight/over/mask**、**decal 加/乘混合**、**asmooth 两 pass**、**light cone 乘色** 与 **通用 alpha 混合**。公共 uniform 仍为第 2 节 14 个，下列文件全部声明。

### 4.1 `pbr_weight2.gdshader`（两/三纹理族）
```glsl
uniform sampler2D over_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D mask_texture : filter_linear_mipmap_anisotropic, repeat_enable;  // 线性（遮罩）
uniform bool use_over_texture = false;
uniform bool use_mask_texture = false;
uniform int  multi_texture_mode = 0;   // 0=VertexAlpha, 1=OverAlpha, 2=MaskAlpha
// P1f（tg1）：over 层的纹理坐标生成（原版 arb2_tg1.vp 的 texgen_1，object-space 平面投影）。
uniform bool over_use_planar_uv = false;
uniform vec2 over_uv_scale = vec2(1.0);         // = .mat aux[1]（缺失回退 aux[0]/1,1）
```
- `w`：mode 0 → `COLOR.a`（顶点色权重）；mode 1 → `over.a`；mode 2 → `mask.a`。
- `mixed = mix(base.rgb, over.rgb, clamp(w,0,1))`；`ALBEDO = mixed * albedo_tint.rgb * vcol`。
- **tg1 的 over UV**：`uv_over = over_use_planar_uv ? local_pos.xz / max(over_uv_scale,1e-4) : uv`（`local_pos = VERTEX`，对象空间）。base 的 `use_planar_uv`/`uv_scale` 仍是 P0 的 tg0 语义（world XZ / aux[0]）。
- 覆盖：3550 个 .mat 中 **tg0=42、tg1=142、weight2_tg1=142**（tg0+tg1 同时出现为 0）。
- 用于：`bus.dif.weight.dif*`（terrain/road 双纹理）、`bus.dif_spec.weight.weight*`、`bus.dif_over_dif_opac`、`bus.dif_spec.mask_dif_spec`。
- 不透明写深度（原族无混合状态时）；ROUGHNESS/SPECULAR/METALLIC 同 `pbr_surface`。

### 4.2 `pbr_decal_add.gdshader` / `pbr_decal_mult.gdshader`
- `pbr_decal_add`：`render_mode blend_add, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx`；`ALBEDO=tex.rgb*tint*vcol`，`ALPHA=tex.a*tint.a*va`（加色贴花 / 夜间光池）。
- `pbr_decal_mult`：`render_mode blend_mul, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx`；`ALBEDO=tex.rgb*tint*vcol`（乘法贴花）。
- 两者都支持 `use_depth_bias` 顶点沿世界法线偏移。

### 4.3 `pbr_surface_alphablend.gdshader`（通用透明受光面）
- `render_mode blend_mix, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx`。
- `ALBEDO = tex.rgb*tint*vcol`，`ALPHA = tex.a*tint.a*va`；`ALPHA_SCISSOR_THRESHOLD=alpha_scissor`（当 `use_alpha_cutout`）。
- 用途：`asmooth` 的 pass2、以及后续 opac/over 半透明受光族。

### 4.4 `unlit_light.gdshader`（光锥乘色）
```glsl
uniform float hdr_gain = 2.0;   // 原版 light.mult = 2·src·dst
```
- `render_mode unshaded, blend_mul, depth_draw_never, cull_back;`
- `ALBEDO = COLOR.rgb * hdr_gain * albedo_tint.rgb`，`ALPHA = 1.0`；无纹理（原版 bus.light 只输出顶点色）。

### 4.5 Converter 扩展约定
- `MaterialSpec.TwoTexture && MultiTexture != None` → `pbr_weight2`，按模式设置 `use_over_texture/use_mask_texture/multi_texture_mode` 与纹理。
- `Blend == Add && Decal` → `pbr_decal_add`；`Blend == Multiply && Decal` → `pbr_decal_mult`。
- `Family == UnlitLight` → `unlit_light`（`hdr_gain=2`）。
- `AlphaSmooth` → 两 pass：pass1 = `pbr_surface_cutout`（`alpha_scissor=0.9`，写深度），`NextPass` = `pbr_surface_alphablend`（`alpha_scissor=0.05`，`use_alpha_cutout=true`），两 pass 共享纹理/参数。
- 其余 P0 规则不变。

### 4.6 env_reflection_add.gdshader（P1e，pass2 加法环境反射）
```glsl
uniform samplerCube legacy_reflection : source_color, filter_linear_mipmap;
uniform vec3 env_tint = vec3(1.0);        // sun.environment/255 × mat.env_factor
uniform float fresnel_amount = 0.85;
uniform float fresnel_bias = 0.04;
uniform float env_energy = 1.0;
```
- `render_mode blend_add, depth_draw_never, unshaded, cull_back, fog_disabled;`；**不声明**第 2 节公共 uniform（精简 pass）。
- R_world = INV_VIEW_MATRIX * reflect(-normalize(VIEW), normalize(NORMAL))；fresnel = clamp(pow(1-N·V,4)*fresnel_amount + fresnel_bias, 0, 1)；ALBEDO = cube(R_world)·env_tint·fresnel·env_energy; ALPHA = 1.0。
- 原版 pass2 的 `v.specular` 是顶点着色器算出的**受光镜面高光**（`LIT(N·H, shininess)·sun.specular`），不是材质常量（2026-10-22 修正：此前误把 `.mat specular` 当常量叠加，车窗整片 +≈1 白光而发白）。受光高光由 pass1 的 PBR `SPECULAR` 承担，pass2 只加环境项。
- Converter 在 dif_opac.add.env（pass1=pbr_surface_alphablend）和 Glass（pass1=glass_tint）上按 ReflectionTobj 存在性挂载；缺 cube/无 shader 时保持单 pass 并 WarnOnce。3 段式柱面环境（见 §4.8）默认不挂载，只有 `BUSDRIVER_LEGACY_ENV=1` 才挂。

### 4.7 `pbr_surface_env_alphablend.gdshader`（P1f，透明受光 env 单 pass）
- 族：`MaterialFamily.SurfaceEnvAlpha`（`add.env` 且 `!decal` 且 Blend=Over/TintAdd；原 85 个材质）。
- `render_mode blend_mix, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx`；公共 uniform 同第 2 节；族 uniform：`gloss_texture`、`use_legacy_env`、`legacy_reflection`、`environment_tint`、`fresnel_amount=0.85`、`fresnel_bias=0.04`、`env_energy=1`。
- `ALBEDO = tex.rgb·albedo_tint.rgb·vcol`（tintadd 时 `albedo_tint=Diffuse×Tint`，over 时 `=Diffuse`）；`ALPHA = tex.a·albedo_tint.a·COLOR.a`；`SPECULAR=specular_amount·tex.a`；`EMISSION=fresnel·gloss·tex.a·environment_tint·cube·env_energy`（匹配原版 α·(tex.a·S + f·tex.a·env)）。
- `tint_opacity` 未写时不作透明度（这些 tintadd/over 材质均未写）；alpha test 用显式 discard。

### 4.8 环境立方图：3 段式柱面环境的识别与重建（2026-11-14）

原版 Bus Driver（以及 Scania TDS）的 `vehicle_reflection.tobj` **不是六面立方图**：

| face 槽 | 0 | 1 | 2 | 3 | 4 | 5 |
|---|---|---|---|---|---|---|
| 路径 | `generic_s` | `generic_s` | `generic_t` | `generic_b` | `generic_s` | `generic_s` |

`generic_s.dds` 是一张 **360° 柱面全景**（天空 + 地平线 + 地面），`generic_t/b.dds` 是顶/底盖。
此前 `CreateCubemap` 把整张柱面图原样塞进 6 个 cube face，反射方向采到的是整幅全景 → 暗部车窗
上出现大片拉伸的灰黑“云影”（即用户反馈的“暗处奇怪黑影”）。

- `DdsTextureFactory.IsCylindricalEnv(tobj)`：识别上述 `s,s,t,b,s,s` 模式。
- `DdsTextureFactory.CreateCylindricalEnvCubemap(tobj)`：按方向重建 6 面 256² RGBA8 + mip：
  - 侧面（±X/±Z）：`u = atan2(x,z)/2π + 0.5`（横向环绕），`v = 0.5 − asin(y)/π`；
  - ±Y：`generic_t/b` 的鱼眼径向映射（`r = θ/(π/2)`，中心=天顶/地底，边缘=地平线）；
  - 双线性采样、按 tobj 路径缓存；缺图/失败返回 null（回退 SSR）。
- `CubemapLibrary.Get`：3 段式走重建；真正的 6 面 cube（例如 ETS2 的 `vehicle_reflection`）不变。
- **bus 玻璃/车漆默认不挂 legacy env**：`MaterialConverter.ShouldUseLegacyEnv` 对 3 段式只在
  `BUSDRIVER_LEGACY_ENV=1` 时返回 true；默认用 Godot SSR/Sky 反射真实场景，避免多云的整片天空在
  暗部被 fresnel 放大成灰黑斑。`BUSDRIVER_NO_CUBE_ENV=1` 可连真正的 cube 也丢弃（A/B 用）。
- Scania 链（`ScaniaMaterialFactory`）仍采样重建后的 cube（按 `env_factor` 缩放），`ScaniaTruckTest PASS`。

A/B（公交场站 `schoolbus2` 出生点，XML6125，同机位）：

```powershell
$env:BUSDRIVER_MAP_SPAWN_POS='2244.76,76.279,-3925.98'
$env:BUSDRIVER_MAP_VEHICLE='vehicle/driveable/XML61251.sii'
$env:BUSDRIVER_MAP_YAW='64.208'
$env:BUSDRIVER_MAP_CAMERA_POS='2237.9,78.1,-3934.8'
$env:BUSDRIVER_MAP_CAMERA_TARGET='2244.8,77.6,-3926.0'
# 默认：车窗干净（SSR）；=1：重建后的柱面 env（原版多云天空反射）
$env:BUSDRIVER_LEGACY_ENV='0'
```

## 5. 色彩/雾标定结论（2026-10-18，实测）

标定场景：`scenes/dev/ColorCalibration.tscn`（`ColorCalibrationScene.cs`），Godot 4.6.3 / Vulkan / Forward+，RTX 5070 Ti。

1. **运行期 `ImageTexture` + `source_color` 会正确做 sRGB→linear**：值 0.251/0.502/0.753 的纹理经 `source_color` sampler 后屏幕回读为 0.251/0.502/0.753（decode）；普通 sampler 为 passthrough（screen 0.537/0.737/0.882）。`StandardMaterial3D.AlbedoTexture` 同样 decode。→ **DDS 颜色贴图无需 CPU sRGB 转换**，现有 `albedo_texture : source_color` 正确。
2. **线性乘子不能加 `source_color`**：`albedo_tint`/`tint_color` 等 uniform 带 hint 会被当作 sRGB 颜色转换（0.18→linear 0.027），使玻璃 tint/材质 diffuse 偏暗；已从所有 shader 移除这些 hint（`albedo_tint`、`tint_color`），纹理仍保留 `source_color`。
3. **光照能量映射线性正确**：`sun_data.diffuse → light_energy=peak/255` 在 Linear tonemap + exposure 1 下，0.18/0.5/0.8 反照率实测 `direct_ratio=0.999/0.994/1.002`；AgX 只是 filmic 曲线（0.18→0.176、0.5→0.548、0.8→0.750），不改变线性标定结论。
4. **Godot 指数雾实测 = `1-exp(-density_g·d)`**（拟合比 1.006）；原版 `1-exp(-(ρd)²)` 无法同形。取半雾距离匹配：`FogDensityScale = 0.83`（sky00 时两者 50% 雾都在 555 m；旧值 1.45 使 200 m 处雾 0.35 vs 原版 0.086 → 场景发灰的主因）。
5. 调试开关：`BUSDRIVER_TONEMAP=linear`、`BUSDRIVER_EXPOSURE`、`BUSDRIVER_NO_FOG`、`BUSDRIVER_FOG_SCALE`。

## 6. Converter 侧约定

- 每个材质创建一个 `ShaderMaterial`，按族选 shader；uniform 名必须与本文档一致。
- 纹理未绑定时保持默认（未设置 sampler 采样为白）；用 `use_*` bool 控制分支。
- `roughness`：`clamp(sqrt(2/(shininess+2)), 0.15, 0.95)`；`specular_amount = clamp(luminance(mat.specular),0,1)`，<0.02 取 0。
- `vertex_color_gain`：`bus.*`=2.0，`dry.*`=1.0。
- `uv_scale`：`aux[0]`（tg0）或 `(1,1)`；标定前先默认不启用 `use_planar_uv`。
- 环境/反射/昼夜等全局参数由 `EnvironmentLighting` 写入 `MaterialGlobals`（后续统一），P0 先用 uniform 默认值 + Converter 从 `sun_data` 取值。
