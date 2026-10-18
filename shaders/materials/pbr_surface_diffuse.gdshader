// pbr_surface_diffuse.gdshader — P0 S2：bus.dif（无高光贴图调制族：世界道具 / 部分建筑件）
// 原版：color = 2·D·tex + S，其中 S 不乘 tex.a（与 dif_spec 的唯一差别）；多数 bus.dif 材质 specular=0。
// Godot 4.6 移植：PBR 受光，高光取半个 specular_amount（"无高光族"的弱高光）。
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
// 本族不使用 use_alpha_cutout / alpha_scissor / use_depth_bias / depth_bias / emission_energy。

varying vec3 world_pos;
varying vec3 vertex_color_rgb;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_rgb = COLOR.rgb;
}

void fragment() {
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);

	ALBEDO = tex.rgb * albedo_tint.rgb * vcol;
	ROUGHNESS = roughness;
	// bus.dif 无高光贴图调制，PBR 高光减半避免与烘焙贴图冲突
	SPECULAR = specular_amount * 0.5;
	METALLIC = metallic;
}
