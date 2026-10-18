// pbr_decal_over.gdshader — P0 S2：bus.dif.a.decal.over / .decal.over（道路标线 / 地面贴花，单族 251 引用）
// 原版：color = 2·D·tex + S；状态 depth{write:false, offset:true} + blend(src_alpha, one_minus_src_alpha)
// Godot 4.6 移植：blend_mix + depth_draw_never（覆盖混合、不写深度），
//   深度偏移用顶点沿世界法线推 depth_bias 米（等价原版 polygon offset），避免与路面 z-fighting。
shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx;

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
// 本族不使用 use_alpha_cutout / alpha_scissor / emission_energy（始终走 over 混合）。

varying vec3 world_pos;
varying vec3 vertex_color_rgb;
varying float vertex_color_alpha;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_rgb = COLOR.rgb;
	vertex_color_alpha = COLOR.a;

	if (use_depth_bias) {
		// 契约 §2：沿世界法线推 depth_bias 米，再转回模型空间写 VERTEX
		vec3 world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
		vec3 biased_world_pos = world_pos + world_normal * depth_bias;
		VERTEX = (inverse(MODEL_MATRIX) * vec4(biased_world_pos, 1.0)).xyz;
	}
}

void fragment() {
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);
	float va = use_vertex_color ? vertex_color_alpha : 1.0;

	ALBEDO = tex.rgb * albedo_tint.rgb * vcol;
	// 原版 α = COLOR0.a·base.a，over 混合
	ALPHA = tex.a * albedo_tint.a * va;

	ROUGHNESS = roughness;
	SPECULAR = specular_amount;
	METALLIC = metallic;
}
