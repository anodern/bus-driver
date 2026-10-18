// unlit_light.gdshader — P1 第二批 U1：光锥乘色（车头灯光锥 / 路灯投下的光池贴片）
// 原版族：bus.light.mult（`light.mult` 效果）
//   原版：顶点程序只输出顶点色（无 albedo 纹理），状态 blend(zero, src_color) → out = dst·src，
//         且整体带 2× 亮度项 → out = dst · (2 · COLOR)
// Godot 4.6 移植：unshaded + blend_mul + depth_draw_never + cull_back；
//   ALBEDO = COLOR.rgb · hdr_gain · albedo_tint.rgb，ALPHA = 1.0（光锥不应额外削减目标 α）。
//   顶点色即"光色 × 强度"，逐顶点插值出光锥的衰减。
shader_type spatial;
render_mode unshaded, blend_mul, depth_draw_never, cull_back;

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
// 本族不使用 albedo_texture（原版 bus.light 无贴图）、use_vertex_color / vertex_color_gain（契约 §4.4 公式
//   直接取 COLOR.rgb）、use_alpha_cutout / alpha_scissor / use_depth_bias / depth_bias / use_planar_uv /
//   uv_scale / roughness / specular_amount / metallic / emission_energy。全部按契约声明。

// ===== 本族专属 uniform（契约 §4.4，名字/默认值逐字一致）=====
uniform float hdr_gain = 2.0;   // 原版 light.mult = 2·src·dst

void fragment() {
	// 原版 bus.light 只输出顶点色；blend_mul 下 out = dst · ALBEDO
	ALBEDO = COLOR.rgb * hdr_gain * albedo_tint.rgb;
	ALPHA = 1.0;
}
