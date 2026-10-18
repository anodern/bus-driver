// pbr_decal_mult.gdshader — P1 第二批 D2：受光乘法贴花（污渍 / 阴影暗化 / 地面暗斑）
// 原版族：bus.dif.mult / bus.dif_spec.mult 等 .mult 变体
//   原版公式：color = 2·D·tex + S
//   原版状态：blend(zero, src_color) → out = dst·src（乘法），depth{write:false, offset:true}
// Godot 4.6 移植：blend_mul + depth_draw_never，保留 PBR 受光；深度偏移见 use_depth_bias。
//   乘法变体不写 ALPHA（保持默认 1.0）：blend_mul 只乘 RGB 通道，目标 α 不变（契约 §4.2 只要求 ALBEDO）。
shader_type spatial;
render_mode blend_mul, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx;

// ===== 公共 uniform（契约 §2，名字/默认值逐字一致）=====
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
// 本族不使用 use_alpha_cutout / alpha_scissor / emission_energy（始终走 mul 混合）。

varying vec3 world_pos;
varying vec3 vertex_color_rgb;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_rgb = COLOR.rgb;

	if (use_depth_bias) {
		// 契约 §2：沿世界法线推 depth_bias 米，再转回模型空间写 VERTEX（等价原版 polygon offset）
		vec3 world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
		vec3 biased_world_pos = world_pos + world_normal * depth_bias;
		VERTEX = (inverse(MODEL_MATRIX) * vec4(biased_world_pos, 1.0)).xyz;
	}
}

void fragment() {
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);

	// 原版 2·D·tex → out = dst · (tex · tint · vcol)；受光项交给 Godot 的 ALBEDO 管线
	ALBEDO = tex.rgb * albedo_tint.rgb * vcol;

	ROUGHNESS = roughness;
	SPECULAR = specular_amount;
	METALLIC = metallic;
}
