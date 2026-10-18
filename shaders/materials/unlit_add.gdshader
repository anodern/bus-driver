// unlit_add.gdshader — P0 S5：bus.flare / dry.*.add 加色光晕（路灯 / 车灯光晕，12+4 材质）
// 原版：dry_vcol_tex —— color = tex × COLOR0，状态 blend(src_alpha, one)（加色），再套 exp² 雾。
// Godot 4.6 移植：unshaded + blend_add + depth_draw_never；ALBEDO 允许 HDR（hdr_gain），靠 Bloom 自然发亮。
shader_type spatial;
render_mode unshaded, blend_add, depth_draw_never, cull_back;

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
// 本族补充 uniform（契约清单未列，Converter 侧可选设置）：HDR 输出增益，>1 让 Bloom 发光
uniform float hdr_gain = 1.0;
// 本族不使用 use_alpha_cutout / alpha_scissor / roughness / specular_amount / metallic / emission_energy。

varying vec3 world_pos;
varying vec3 vertex_color_rgb;
varying float vertex_color_alpha;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_rgb = COLOR.rgb;
	vertex_color_alpha = COLOR.a;

	if (use_depth_bias) {
		// 光晕/光池贴片：沿世界法线推出 depth_bias，避免与地面共面闪烁
		vec3 world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
		vec3 biased_world_pos = world_pos + world_normal * depth_bias;
		VERTEX = (inverse(MODEL_MATRIX) * vec4(biased_world_pos, 1.0)).xyz;
	}
}

void fragment() {
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	// 原版 dry_vcol_tex：color = tex × COLOR0（加色光晕；顶点色是光色×强度）
	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);
	float va = use_vertex_color ? vertex_color_alpha : 1.0;

	// blend_add：Godot 使用 src_alpha·color + dst，与原版 add 一致；HDR 值交给 Bloom
	ALBEDO = tex.rgb * albedo_tint.rgb * vcol * hdr_gain;
	ALPHA = tex.a * albedo_tint.a * va;
}
