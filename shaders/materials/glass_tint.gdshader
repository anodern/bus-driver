// glass_tint.gdshader — P0.5 S7：bus.none_spec.add.env.tintadd（车窗 / 建筑玻璃，100 材质）
// 原版两 pass：pass1 over(2·D·tint.rgb, α=tint_opacity) + pass2 add(S + f·environment·cube)
// P0.5 用半透明 tint 玻璃近似（后续 P1 再做屏幕折射 / tintadd 精确混合）。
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

// ===== 族专属 uniform（契约 §3.5）=====
uniform vec4 tint_color : source_color = vec4(1.0);
uniform float tint_opacity = 0.55;
// 本族不使用 albedo_texture / use_alpha_cutout / alpha_scissor / use_depth_bias / depth_bias /
// use_planar_uv / uv_scale / roughness / specular_amount / metallic / emission_energy。

varying vec3 vertex_color_rgb;
varying float vertex_color_alpha;

void vertex() {
	vertex_color_rgb = COLOR.rgb;
	vertex_color_alpha = COLOR.a;
}

void fragment() {
	// 原版 none_spec：color = 2·D·tint.rgb，α = tint.a（无贴图）
	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);

	ALBEDO = tint_color.rgb * vcol;
	ALPHA = tint_opacity * albedo_tint.a;

	// 原版玻璃高光极强、几乎镜面：固定 ROUGHNESS/SPECULAR（契约 §3.5）
	ROUGHNESS = 0.06;
	SPECULAR = 1.0;
	METALLIC = 0.0;
}
