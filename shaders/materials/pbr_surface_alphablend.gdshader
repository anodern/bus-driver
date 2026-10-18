// pbr_surface_alphablend.gdshader — P1 第二批 A1：通用透明受光面
// 原版族：
//   bus.dif.a.asmooth 的 pass2 —— pass1 用 0.9 阈值写深度裁形，pass2 用 0.05 over 混合补边缘（契约 §4.5）
//   bus.dif.over / bus.dif_opac / bus.none_spec.over 等半透明 over/opac 受光族
//   原版公式：color = 2·D·tex + S，α = COLOR0.a·tex.a
//   原版状态：blend(src_alpha, one_minus_src_alpha) + depth{write:false}
// Godot 4.6 移植：blend_mix + depth_draw_never；保留 PBR 受光（不用 unshaded）。
//   use_alpha_cutout=true 时按 alpha_scissor 做 alpha test（asmooth pass2 用 0.05）。
//
// ⚠ 与契约 §4.3 字面写法的唯一偏离：这里用显式 discard 而不是 ALPHA_SCISSOR_THRESHOLD。
//   实测（Godot 4.6.3 / Forward+ / Vulkan，%TEMP% 独立工程对照）：
//   1) ALPHA_SCISSOR_THRESHOLD 是"整个 shader 级"的静态开关——只要代码里任何分支写过它，
//      该 shader 的所有材质都启用 alpha scissor；未执行赋值的分支阈值保持默认 1.0
//      → use_alpha_cutout=false 时会把 ALPHA<1.0 的像素全部丢弃（整片消失）。
//   2) 启用 alpha scissor 的材质会被强制走不透明管线，blend_mix 失效（实测 alpha=0.5 输出为不透明色）。
//   因此 `if (use_alpha_cutout) { ALPHA_SCISSOR_THRESHOLD = alpha_scissor; }` 既不能安全默认关闭，
//   也会破坏本 shader 的透明混合；显式 discard 语义等价且保留 blend_mix。建议 Lead 同步修订契约 §4.3/§4.5。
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
// 本族不使用 use_depth_bias / depth_bias / emission_energy（透明面不做多边形偏移；发光交给 pbr_emissive）。
// 注意：use_alpha_cutout 在本族用"显式 discard"实现（见文件头说明），不写 ALPHA_SCISSOR_THRESHOLD。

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
	// 原版 α = COLOR0.a·base.a；over 混合
	float alpha = tex.a * albedo_tint.a * va;
	ALPHA = alpha;
	// asmooth 两 pass：pass2 用 0.05 阈值丢弃 pass1 已覆盖的过薄边缘（契约 §4.5）。
	// 用显式 discard 等价实现 alpha test，避免 ALPHA_SCISSOR_THRESHOLD 强制不透明管线（见文件头）。
	if (use_alpha_cutout && alpha < alpha_scissor) {
		discard;
	}

	ROUGHNESS = roughness;
	SPECULAR = specular_amount;
	METALLIC = metallic;
}
