# 材质 shader 接口契约（P0 首批 6+1 个 shader）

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
| `shaders/materials/unlit_vcol_tex.gdshader` | `bus.sign`/`dry.sign` | unshaded + alpha scissor |
| `shaders/materials/unlit_add.gdshader` | `bus.flare`/`dry.*.add` | unshaded + blend_add |
| `shaders/materials/unlit_shadow_sub.gdshader` | `dry.*.decal.sub` | unshaded + blend_mix 黑 albedo |
| `shaders/materials/water.gdshader` | `bus.water` | 不透明，自定义法线 + 距离三段色 + 可选 legacy 反射 |
| `shaders/materials/glass_tint.gdshader` | `bus.none_spec.add.env.tintadd`（P0.5） | 半透明，tint 玻璃 |

所有文件放在 `shaders/materials/`；Godot 4.6 spatial shader，不用 `#include`（避免运行时 include 问题）。

## 2. 公共 uniform（所有文件都声明；用不到的也会被 Converter 设默认值）

```glsl
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4  albedo_tint : source_color = vec4(1.0);
uniform bool  use_vertex_color = true;       // 网格必须已写 COLOR 通道
uniform float vertex_color_gain = 2.0;       // 原版 2×；dry 族=1.0
uniform bool  use_alpha_cutout = false;
uniform float alpha_scissor = 0.05;          // 原版 gequal 0.05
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
uniform float emission_gain = 2.0;   // 原版 2× 亮度项
uniform float night_blend = 1.0;     // 0=全受光，1=全自发光（昼夜过渡）
```
- `lum = texture(albedo_texture, uv).a * night_blend`
- `ALBEDO = tex.rgb * albedo_tint.rgb * vcol * (1.0 - lum)`
- `EMISSION = tex.rgb * albedo_tint.rgb * vcol * lum * emission_gain`
- 若 `use_alpha_cutout`：`ALPHA = tex.a * va`，`ALPHA_SCISSOR_THRESHOLD = alpha_scissor`。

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
- `ALBEDO = tint_color.rgb * vcol; ALPHA = tint_opacity * albedo_tint.a; ROUGHNESS = 0.06; SPECULAR = 1.0;`
- `render_mode blend_mix, depth_draw_never, cull_back;`（后续 P1 再做屏幕折射）。

## 4. Converter 侧约定

- 每个材质创建一个 `ShaderMaterial`，按族选 shader；uniform 名必须与本文档一致。
- 纹理未绑定时保持默认（未设置 sampler 采样为白）；用 `use_*` bool 控制分支。
- `roughness`：`clamp(sqrt(2/(shininess+2)), 0.15, 0.95)`；`specular_amount = clamp(luminance(mat.specular),0,1)`，<0.02 取 0。
- `vertex_color_gain`：`bus.*`=2.0，`dry.*`=1.0。
- `uv_scale`：`aux[0]`（tg0）或 `(1,1)`；标定前先默认不启用 `use_planar_uv`。
- 环境/反射/昼夜等全局参数由 `EnvironmentLighting` 写入 `MaterialGlobals`（后续统一），P0 先用 uniform 默认值 + Converter 从 `sun_data` 取值。
