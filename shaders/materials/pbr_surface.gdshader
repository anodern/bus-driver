// pbr_surface.gdshader — P0 首批 S1：世界受光基础（地形 / 道路 / 人行道 / 建筑 / 零件）
// 原版族：bus.dif_spec（含 .weight / .tg0 / building.day / 零件）
//   原版公式：color = 2·D·tex + tex.a·S
//   D = COLOR0·(sun.ambient + sun.diffuse·max(N·L,0) + truck 项)，S = Blinn-Phong 高光
// Godot 4.6 移植：ALBEDO = 贴图 × albedo_tint × 顶点色；ROUGHNESS/SPECULAR/METALLIC 由材质换算；
//   光照 / 实时阴影 / SDFGI / SSAO / SSR 全部交给 Godot 引擎。
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx, depth_draw_opaque;

// ===== 公共 uniform（契约 docs/material-shader-contract.md §2，名字/默认值逐字一致）=====
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 albedo_tint = vec4(1.0);
uniform bool use_vertex_color = true;
uniform float vertex_color_gain = 2.0;
uniform bool use_alpha_cutout = false;
uniform float alpha_scissor = 0.05;
uniform bool use_depth_bias = false;
uniform float depth_bias = 0.002;
uniform bool use_planar_uv = false;
uniform vec2 uv_scale = vec2(1.0);
uniform float roughness = 0.85;
uniform float specular_amount = 0.0;
uniform float metallic = 0.0;
uniform float emission_energy = 0.0;
// 本族不使用 use_alpha_cutout / alpha_scissor / use_depth_bias / depth_bias / emission_energy：
// .a（alpha test）变体由 pbr_surface_cutout.gdshader 承担；这些 uniform 仍按契约声明。
// 原版 dif_spec 的高光项是 tex.a·S：base 贴图 alpha 用作玻璃/金属高光遮罩（建筑窗户常见）。
uniform bool use_specular_mask = false;

varying vec3 world_pos;         // 世界坐标（tg0 平面 UV 用）
varying vec3 vertex_color_rgb;  // COLOR.rgb 插值（顶点色，等价契约里的 COLOR.rgb）

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_rgb = COLOR.rgb;
}

void fragment() {
	// 公共 UV 规则：use_planar_uv（tg0）→ 世界 XZ / uv_scale；否则网格 UV
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	// 公共顶点色规则：vcol = clamp(COLOR.rgb * vertex_color_gain, 0, 1)
	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);

	// 原版 2·D·tex：2× 过亮系数由 Converter 设 vertex_color_gain=2.0 吸收
	ALBEDO = tex.rgb * albedo_tint.rgb * vcol;
	// Converter：roughness = clamp(sqrt(2/(shininess+2)), 0.15, 0.95)
	ROUGHNESS = roughness;
	// Converter：specular_amount = clamp(luminance(mat.specular), 0, 1)，<0.02 取 0
	// use_specular_mask：复刻原版 tex.a·S（建筑的玻璃/金属区才有高光）
	SPECULAR = specular_amount * (use_specular_mask ? tex.a : 1.0);
	METALLIC = metallic;
}
