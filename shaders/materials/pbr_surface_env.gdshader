// pbr_surface_env.gdshader — P0 S3：bus.dif_spec.add.env / building.add.env.day / paint.*
//   车辆主体（驾驶车辆 58/99 材质）与白天建筑反射。
// 原版公式：
//   固定色族：color = 2·D·tex + tex.a·S + f·tex.a·environment·cube(R)
//            f = sat((1 - N·R)·fresnel_scale + fresnel_bias)
//   车漆族：  painted = base·paint_color；mix = lerp(base, painted, base.a)；env = gloss.a·environment·cube(R)
// Godot 4.6 移植：默认走 Godot 真实反射（Sky / ReflectionProbe / SSR，不采样立方图）；
//   仅当 use_legacy_env=true 时采样原版 vehicle_reflection 立方图，把环境项加进 EMISSION。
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

// ===== 族专属 uniform（契约 §3.1）=====
uniform sampler2D gloss_texture : filter_linear, repeat_enable;   // 只用 .a 作反射/高光遮罩
uniform bool use_paint = false;
uniform vec3 paint_color = vec3(1.0);                             // car_colors.def 运行时选择
uniform bool use_legacy_env = false;                              // 默认 false：用 Godot 探针/Sky/SSR
uniform samplerCube legacy_reflection : source_color, filter_linear_mipmap;     // 原版 vehicle_reflection 6 面
uniform vec3 environment_tint = vec3(1.0);                        // sun_data.environment/255 * env_factor
uniform float fresnel_scale = 0.5;
uniform float fresnel_bias = 0.05;
// 原版 dif_spec.add.env：高光/环境反射都乘 tex.a（建筑的玻璃/金属遮罩）；
// 三纹理变体（dif_mask.add.spec.add.env）改用 texture[1].a 作 spec 遮罩。
uniform bool use_specular_mask = false;
uniform bool use_gloss_specular_mask = false;
// 本族不使用 use_alpha_cutout / alpha_scissor / use_depth_bias / depth_bias / emission_energy（契约要求全部声明）。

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

	// 原版 paint：painted = base·paint_color，按 base.a 作漆面遮罩混合（非 paint 材质 paint_color=1，结果不变）
	vec3 paint_mixed = mix(tex.rgb, tex.rgb * paint_color, use_paint ? tex.a : 0.0);
	ALBEDO = paint_mixed * albedo_tint.rgb * vcol;

	// 原版高光/环境反射遮罩：tex.a（双纹理）或 texture[1].a（三纹理 spec mask）。
	// 只在遮罩区把 roughness 拉到镜面档并保留 specular，未遮罩区保持原 roughness 且 specular=0，
	// 这样建筑的玻璃窗才会单独反光（Godot 的 Sky/SSR/SDFGI 反射走 PBR specular）。
	float spec_mask = 1.0;
	if (use_specular_mask) {
		spec_mask = use_gloss_specular_mask ? texture(gloss_texture, uv).a : tex.a;
	}
	// 车漆由 Converter 给低 roughness（0.1~0.2）；Godot 反射（Sky/Probe/SSR）在这里生效
	ROUGHNESS = use_specular_mask ? mix(roughness, min(roughness, 0.08), spec_mask) : roughness;
	SPECULAR = specular_amount * spec_mask;
	METALLIC = metallic;

	// 原版环境反射项：f·gloss.a·environment·cube(R)。默认 use_legacy_env=false → 不采样立方图。
	vec3 legacy_env = vec3(0.0);
	if (use_legacy_env) {
		vec3 N = normalize(NORMAL);        // 片元 NORMAL 是视空间法线
		vec3 V = normalize(-VERTEX);       // 片元 VERTEX 是视空间坐标 → 表面指向相机
		vec3 R_view = reflect(-V, N);      // 视空间镜面反射方向
		vec3 R_world = (INV_VIEW_MATRIX * vec4(R_view, 0.0)).xyz;
		// 原版 f = sat((1-N·R)·fresnel.w + fresnel.z)；镜面反射下 N·R = N·V
		float ndv = clamp(dot(N, V), 0.0, 1.0);
		float fresnel = clamp((1.0 - ndv) * fresnel_scale + fresnel_bias, 0.0, 1.0);
		// 原版双纹理族用 base.a 作反射遮罩，三纹理族用 texture[1].a（已由 spec_mask 统一）。
		vec3 cube = texture(legacy_reflection, normalize(R_world)).rgb;
		legacy_env = fresnel * spec_mask * environment_tint * cube;
	}
	EMISSION = legacy_env;
}
