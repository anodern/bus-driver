// unlit_vcol_tex.gdshader — P0 S5：bus.sign / dry.sign 招牌（无光照，纹理 × 顶点色，alpha test）
// 原版：generic/dry_vcol_tex —— color = tex × COLOR0，无任何动态光照；
//   bus.sign 状态为 alpha{gequal, 0.05} + decal + over，即招牌贴片。
// Godot 4.6 移植：unshaded（禁止再叠加引擎光照，顶点色已经是烘焙亮度）；
//   ALPHA_SCISSOR_THRESHOLD 精确等价原版 alpha test；use_depth_bias 提供贴墙招牌的顶点偏移。
shader_type spatial;
render_mode unshaded, cull_back;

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
// 本族不使用 use_alpha_cutout（始终 alpha scissor）/ roughness / specular_amount / metallic / emission_energy。

varying vec3 world_pos;
varying vec3 vertex_color_rgb;
varying float vertex_color_alpha;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_rgb = COLOR.rgb;
	vertex_color_alpha = COLOR.a;

	if (use_depth_bias) {
		// 原版招牌是 decal（polygon offset）：沿世界法线推 depth_bias 米再转回模型空间
		vec3 world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
		vec3 biased_world_pos = world_pos + world_normal * depth_bias;
		VERTEX = (inverse(MODEL_MATRIX) * vec4(biased_world_pos, 1.0)).xyz;
	}
}

void fragment() {
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	// 原版 dry_vcol_tex：color = tex × COLOR0（dry 族 vertex_color_gain 由 Converter 设 1.0）
	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);
	float va = use_vertex_color ? vertex_color_alpha : 1.0;

	ALBEDO = tex.rgb * albedo_tint.rgb * vcol;
	ALPHA = tex.a * albedo_tint.a * va;
	// 原版 rs/a_*.rs：alpha{func:gequal, ref:0.05}
	ALPHA_SCISSOR_THRESHOLD = alpha_scissor;
}
