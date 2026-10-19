// pbr_surface_env_alphablend.gdshader — P1f：单 pass 透明受光环境反射面
// 原版族：bus.dif_spec.add.env.over / bus.dif_spec.add.env.tintadd（含 wos.* 前缀）
//   状态（.rs）：depth{write:false} + blend(src_alpha, one_minus_src_alpha | const_color)
//   着色器（arb2.fp）：color = 2·D·tex + tex.a·S + f·tex.a·environment·cube(R)
//                      α     = COLOR0.a·tex.a
//                      f     = sat((1−N·R)·fresnel.w + fresnel.z)
// Godot 4.6 移植：blend_mix + depth_draw_never（透明队列），保留 PBR 受光；
//   环境项放进 EMISSION（受 ALPHA 混合），不写深度、不做多边形偏移。
//   原版 S 项与环境项都乘 tex.a，本 shader 把 tex.a 折进 SPECULAR/EMISSION，
//   混合阶段再由 ALPHA 统一乘一次，等价于 α·(tex.a·S + f·tex.a·env)。
//   原版 Fresnel 是线性形式；常量未知，这里沿用 P1e env_reflection_add 的 pow4 边缘近似，
//   保证与 Glass/dif_opac.add.env 的 pass2 观感一致（有意取舍，见 P1f 报告）。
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
// 本族不使用 emission_energy / use_depth_bias / depth_bias（env 强度由 env_energy 控制；
// 透明面不做深度偏移），按契约仍声明以保持公共 uniform 集合一致。

// ===== 族专属 uniform =====
// 三纹理 add.env 的 gloss 图只用 .a 作反射遮罩；二纹理族未绑定时采样为白（α=1）。
uniform sampler2D gloss_texture : filter_linear, repeat_enable;
uniform bool use_legacy_env = false;
uniform samplerCube legacy_reflection : source_color, filter_linear_mipmap;
uniform vec3 environment_tint = vec3(1.0);   // sun_data.environment/255 × 材质 env_factor
uniform float fresnel_amount = 0.85;
uniform float fresnel_bias = 0.04;
uniform float env_energy = 1.0;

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

	// 原版 color 的漫反射项：2·D·tex（gain=2 已由顶点色承担）；albedo_tint 承载 Diffuse×Tint。
	ALBEDO = tex.rgb * albedo_tint.rgb * vcol;
	// 原版 α = COLOR0.a·base.a；over/tintadd 都不用 tint_opacity 作 α。
	float alpha = tex.a * albedo_tint.a * va;
	ALPHA = alpha;

	ROUGHNESS = roughness;
	// 原版 S 项乘 tex.a（见文件头）；混合阶段再乘 ALPHA，避免比原版亮。
	SPECULAR = specular_amount * tex.a;
	METALLIC = metallic;

	vec3 env = vec3(0.0);
	if (use_legacy_env) {
		vec3 N = normalize(NORMAL);       // 片元 NORMAL 是视空间法线
		vec3 V = normalize(VIEW);         // 片元 → 相机（视空间）
		vec3 R_view = reflect(-V, N);     // 相机 → 片元 的入射方向反射出去
		vec3 R_world = (INV_VIEW_MATRIX * vec4(R_view, 0.0)).xyz;
		float ndv = clamp(dot(N, V), 0.0, 1.0);
		float fresnel = clamp(pow(1.0 - ndv, 4.0) * fresnel_amount + fresnel_bias, 0.0, 1.0);
		float gloss = texture(gloss_texture, uv).a;
		env = fresnel * gloss * tex.a * environment_tint
			* texture(legacy_reflection, normalize(R_world)).rgb * env_energy;
	}
	// 原版 env 项在源色内，随 α 混合；EMISSION 在 Godot 透明管线同样受 ALPHA 调制。
	EMISSION = env;

	// 本族通常无 alpha test；保留公共开关（显式 discard，避免 ALPHA_SCISSOR_THRESHOLD 强制不透明管线）。
	if (use_alpha_cutout && alpha < alpha_scissor) {
		discard;
	}
}
