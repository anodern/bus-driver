// env_reflection_add.gdshader — P1e：半透明族 pass2（加法环境反射）
// 原版两 pass 族的第二个 pass（add + *_textured_env.ts）：
//   bus.dif_opac.add.env      pass1 = over(2·D·base·tint.rgb, α=base.a·tint.a)
//   bus.none_spec.add.env.tintadd  pass1 = over(2·D·tint.rgb, α=tint.a)
//   两者 pass2: color = v.specular + cube(R)·environment·fresnel, f = sat((1−N·V)⁴·amount + bias)
// 注意原版 v.specular 是**受光镜面高光**（vp 里 LIT(N·H, shininess)·sun.specular），不是材质常量；
// 移植侧由 pass1 的 PBR SPECULAR 承担，本 pass 只输出环境加法项（曾把 .mat specular 当常量叠加 → 玻璃发白）。
// 本 shader 只负责 pass2：unshaded + blend_add，不写深度，反射强度只由菲涅耳决定。
// Converter 用 Material.NextPass 挂到 pass1（pbr_surface_alphablend / glass_tint）之后。
//
// 与 pbr_surface_env 的 legacy 反射项保持同一套空间约定：
//   Godot 4 片元 NORMAL 为视空间法线，VIEW 为片元→相机的视空间单位向量，
//   入射方向 = -VIEW，故 R_view = reflect(-VIEW, NORMAL)；再经 INV_VIEW_MATRIX 转世界空间采样立方图。
// render_mode:
//   blend_add      原版加法 pass
//   unshaded       pass1 已做受光（含受光高光），pass2 只输出加法环境色
//   depth_draw_never 透明 pass 不写深度（与 pass1 一致，靠深度测试被不透明物遮挡）
//   fog_disabled   加法混合若吃雾会把雾色当成光加上去（Godot 也建议 blend_add 关雾）
shader_type spatial;
render_mode blend_add, depth_draw_never, unshaded, cull_back, fog_disabled;

// ===== pass2 专属 uniform =====
// 原版 vehicle_reflection / generic_reflection 六面立方（材质 texture_reflection 槽）。
uniform samplerCube legacy_reflection : source_color, filter_linear_mipmap;
// sun_data.environment/255 × 材质 env_factor（0–255 过曝也允许），在 Converter 侧算好传入。
uniform vec3 env_tint = vec3(1.0);
// 菲涅耳斜率（原版 fresnel 常量族；默认 0.85）。
uniform float fresnel_amount = 0.85;
// 菲涅耳常数项，正入射时的最低反射率；0.04 约等于常见电介质 F0。
uniform float fresnel_bias = 0.04;
// 环境强度调试乘子（默认 1，标定/对比时调）。
uniform float env_energy = 1.0;

void fragment() {
	vec3 N = normalize(NORMAL);      // 视空间法线
	vec3 V = normalize(VIEW);       // 片元 → 相机（视空间）
	vec3 R_view = reflect(-V, N);   // 相机 → 片元 的入射方向反射出去
	vec3 R_world = (INV_VIEW_MATRIX * vec4(R_view, 0.0)).xyz;

	// 原版 f = sat((1−dot(N,V))·fresnel + bias)；这里用 4 次方近似玻璃/车漆的窄高光边缘。
	float ndv = clamp(dot(N, V), 0.0, 1.0);
	float fresnel = clamp(pow(1.0 - ndv, 4.0) * fresnel_amount + fresnel_bias, 0.0, 1.0);

	vec3 cube = texture(legacy_reflection, normalize(R_world)).rgb;
	// 原版 pass2：color = v.specular + f·environment·cube。
	// v.specular 是受光镜面高光，不是材质常量：这里只保留环境项（高光由 pass1 的 PBR SPECULAR 提供）。
	ALBEDO = cube * env_tint * fresnel * env_energy;
	// 加法混合下 alpha 只作混合因子，固定 1 保留完整加法项。
	ALPHA = 1.0;
}
