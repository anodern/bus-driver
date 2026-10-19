// glass_tint.gdshader — P0.5 S7 / P1e：bus.none_spec.add.env.tintadd（车窗 / 建筑玻璃，100 材质）
// 原版两 pass：pass1 over(2·D·tint.rgb, α=tint_opacity) + pass2 add(S + f·environment·cube)
// P1e：pass1 仍用本 shader（tint + alpha + 受光），pass2 由 Converter 挂 env_reflection_add.gdshader；
//      挂上 pass2 时 Converter 把 specular_amount 置 0，反射只来自环境加法项，避免 PBR 高光叠加。
//      单 pass 兜底（无反射立方）时 Converter 仍设 specular_amount=1，保留 P0.5 的强高光观感。
shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx;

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

// ===== 族专属 uniform（契约 §3.5）=====
uniform vec4 tint_color = vec4(1.0);
uniform float tint_opacity = 0.55;
// 本族不使用 albedo_texture / use_alpha_cutout / alpha_scissor / use_depth_bias / depth_bias /
// use_planar_uv / uv_scale / roughness / metallic / emission_energy。
// specular_amount 由 Converter 控制：单 pass=1（P0.5 强高光），挂 pass2=0（反射交给加法环境项）。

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

	// 原版玻璃高光极强、几乎镜面：ROUGHNESS 固定 0.06；SPECULAR 由 Converter 按是否挂 pass2 设置。
	ROUGHNESS = 0.06;
	SPECULAR = specular_amount;
	METALLIC = 0.0;
}
