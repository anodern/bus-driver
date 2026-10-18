// pbr_surface_cutout.gdshader — P0 S2：bus.dif_spec / bus.dif 的 .a 变体（镂空植被 / 贴片）
// 原版：color = 2·D·tex（+ tex.a·S），渲染状态 alpha{func:gequal, ref:0.05}（rs/a_*.rs）
// Godot 4.6 移植：PBR 受光 + ALPHA_SCISSOR_THRESHOLD 精确等价原版 alpha test。
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx, depth_draw_opaque;

// ===== 公共 uniform（契约 §2，名字/默认值逐字一致）=====
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 albedo_tint : source_color = vec4(1.0);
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
// 本族不使用 use_depth_bias / depth_bias / emission_energy（契约要求全部声明）。
// use_alpha_cutout 对本族无效：本 shader 就是"永远 alpha scissor"的 .a 族。

varying vec3 world_pos;
varying vec3 vertex_color_rgb;
varying float vertex_color_alpha;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_rgb = COLOR.rgb;
	vertex_color_alpha = COLOR.a;
}

void fragment() {
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);
	float va = use_vertex_color ? vertex_color_alpha : 1.0;

	ALBEDO = tex.rgb * albedo_tint.rgb * vcol;
	// 原版 α = COLOR0.a·base.a；alpha test 阈值 0.05
	ALPHA = tex.a * albedo_tint.a * va;
	ALPHA_SCISSOR_THRESHOLD = alpha_scissor;

	ROUGHNESS = roughness;
	SPECULAR = specular_amount;
	METALLIC = metallic;
}
