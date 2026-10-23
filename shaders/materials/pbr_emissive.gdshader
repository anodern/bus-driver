// pbr_emissive.gdshader — P0 S4：bus.dif_lum（夜间亮窗 / 灯箱 / 部分建筑 / 车轮）
// 原版公式：lum = mix(2·D·tex + S, tex.rgb, base.a)
//   贴图 α 是"亮度掩码"而不是透明通道：α=1 的像素直接用贴图原色（不受光/自发光），α=0 正常受光。
// Godot 4.6 移植：ALBEDO / EMISSION 拆分，自发光走 HDR（>1 交给 Bloom），night_blend 控制昼夜过渡。
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx, depth_draw_opaque;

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

// ===== 族专属 uniform（契约 §3.2）=====
uniform float emission_gain = 1.0;   // 自发光分支 1×（原版 dif_lum 的 2× 只作用于受光项）
uniform float night_blend = 1.0;     // 0=全受光，1=全自发光（昼夜过渡）
// 本族不使用 use_depth_bias / depth_bias（契约要求全部声明）。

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

	// 贴图 α = 亮度掩码（不是透明度）；night_blend 做昼夜过渡
	float lum = clamp(tex.a * night_blend, 0.0, 1.0);

	// 原版 mix(lit, tex, lum)：受光部分与自发光部分互补；自发光项不乘顶点色（见
	// pbr_emissive_add 的说明：dif_lum 的 arb2.fp 自发光分支直接输出贴图原色）。
	ALBEDO = tex.rgb * albedo_tint.rgb * vcol * (1.0 - lum);
	// emission_energy 是契约 §2 的全局校准：0 表示未设置，按 1.0 处理，保持族默认自发光
	float global_emission = emission_energy > 0.0 ? emission_energy : 1.0;
	EMISSION = tex.rgb * albedo_tint.rgb * lum * emission_gain * global_emission;

	ROUGHNESS = roughness;
	SPECULAR = specular_amount;
	METALLIC = metallic;

	// bus.dif_lum 的 .a 变体：alpha test gequal 0.05（α 同时是亮度掩码，此处只在镂空变体输出透明度）
	if (use_alpha_cutout) {
		ALPHA = tex.a * albedo_tint.a * va;
		ALPHA_SCISSOR_THRESHOLD = alpha_scissor;
	}
}
