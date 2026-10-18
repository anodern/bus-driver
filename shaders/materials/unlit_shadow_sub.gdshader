// unlit_shadow_sub.gdshader — P0 S5：dry.*.decal.sub 阴影贴花（车辆 / 建筑投影，2 材质）
// 原版：C = Cd·(1 - Cs)，Cs = 灰度阴影强度（dry_vcol_tex：tex.rgb × COLOR0.rgb）。
// Godot 4.6 移植：blend_mix + ALBEDO=0 → out = dst·(1 - ALPHA)；
//   灰度源下 luminance(tex.rgb·albedo_tint.rgb) 即原版 Cs，减色结果精确等价。
shader_type spatial;
render_mode unshaded, blend_mix, depth_draw_never, cull_back;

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
// 本族不使用 use_alpha_cutout / alpha_scissor / roughness / specular_amount / metallic / emission_energy；
// 也不读顶点色 RGB（减色只用源亮度，不需要颜色）。

varying vec3 world_pos;            // 世界坐标（平面 UV）
varying float vertex_color_alpha;  // COLOR.a（阴影强度调制）

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_alpha = COLOR.a;

	if (use_depth_bias) {
		// 阴影贴花是 decal：沿世界法线推出 depth_bias，避免与地面共面闪烁
		vec3 world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
		vec3 biased_world_pos = world_pos + world_normal * depth_bias;
		VERTEX = (inverse(MODEL_MATRIX) * vec4(biased_world_pos, 1.0)).xyz;
	}
}

void fragment() {
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	float va = use_vertex_color ? vertex_color_alpha : 1.0;

	// 原版 sub：dst' = dst·(1 - Cs)。取 ALBEDO=0，则 Godot blend_mix 得到 dst·(1 - ALPHA)
	ALBEDO = vec3(0.0);
	// luminance(tex.rgb × albedo_tint.rgb)（Rec.709 权重）
	float lum = dot(tex.rgb * albedo_tint.rgb, vec3(0.2126, 0.7152, 0.0722));
	ALPHA = clamp(lum * albedo_tint.a * va, 0.0, 1.0);
}
