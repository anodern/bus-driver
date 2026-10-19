// pbr_weight2.gdshader — P1 第二批 W1：两/三纹理 weight / over / mask 混合族
// 原版族（契约 docs/material-shader-contract.md §4.1）：
//   bus.dif.weight.dif*         地形/道路双纹理：w = COLOR.a（PMG 顶点色 α 当权重）
//   bus.dif_spec.weight.weight* 双纹理（tg1）：w = over.a / COLOR.a
//   bus.dif_over_dif_opac       over 透明度作权重：w = over.a
//   bus.dif_spec.mask_dif_spec  独立遮罩图作权重：w = mask.a
//   原版公式：color = 2·D·mix(tex0, tex1, w) + [tex0.a]·S
//               D = COLOR0·(sun.ambient + sun.diffuse·max(N·L,0) + truck 项)，S = Blinn-Phong 高光
//   第二套 UV：tg1 变体的 over 纹理不用网格 UV，而由顶点程序按对象空间位置做平面投影
//   （result.texcoord[1] = dot(position, texgen_1.gen_x/gen_y)，gen 由材质 aux[1] 派生）；
//   tg0 则作用于 base（texcoord[0]，缩放 aux[0]）。两者可同时出现，各管一层。
//   通道语义（over.a / mask.a 到底是谁的 α）在原版里仍标 ❓（04 §7-3、05 §13-9）；
//   本 shader 按契约字面实现：w 直接取指定贴图的 .a，再 clamp 到 0..1，不做二次解释。
// Godot 4.6 移植：ALBEDO = mix(base.rgb, over.rgb, w) × albedo_tint × vcol；不透明写深度（原族无混合状态）；
//   光照 / 实时阴影 / SDFGI / SSAO / SSR 全部交给 Godot 引擎（同 pbr_surface）。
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
// 本族不使用 use_alpha_cutout / alpha_scissor / use_depth_bias / depth_bias / emission_energy：
// 原 weight 族不透明、无混合状态；这些 uniform 仍按契约声明（Converter 会统一设默认值）。

// ===== 本族专属 uniform（契约 §4.1，名字/默认值逐字一致）=====
uniform sampler2D over_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D mask_texture : filter_linear_mipmap_anisotropic, repeat_enable;  // 线性（遮罩）
uniform bool use_over_texture = false;
uniform bool use_mask_texture = false;
uniform int multi_texture_mode = 0;   // 0=VertexAlpha, 1=OverAlpha, 2=MaskAlpha
// over 层的第二套 UV（原版 tg1）：对象空间 XZ 平面投影，缩放来自材质 aux[1]。
// 未启用时 over 复用 base 的 uv（网格 UV，或 tg0 的 world XZ 平面 UV）。
uniform bool over_use_planar_uv = false;
uniform vec2 over_uv_scale = vec2(1.0);

varying vec3 world_pos;         // 世界坐标（tg0 平面 UV 用）
varying vec3 local_pos;         // 对象空间坐标（tg1 over 平面 UV 用；原版 gen 即作用在 vertex.position）
varying vec3 vertex_color_rgb;  // COLOR.rgb 插值（顶点色）
varying float vertex_color_alpha;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	local_pos = VERTEX;
	vertex_color_rgb = COLOR.rgb;
	vertex_color_alpha = COLOR.a;
}

void fragment() {
	// 公共 UV 规则：use_planar_uv（tg0）→ 世界 XZ / uv_scale；否则网格 UV
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	// over 的 UV：tg1 → 对象空间 XZ / over_uv_scale（近似：暂未应用 gen 的对象旋转/轴向；
	// 道路/地形实例的局部轴与世界轴基本一致）。否则与 base 共用 uv。
	vec2 uv_over = over_use_planar_uv ? local_pos.xz / max(over_uv_scale, vec2(0.0001)) : uv;

	vec4 base = texture(albedo_texture, uv);
	// 未绑定 over 时不采样（契约 §5）：退化为 base，等价单纹理
	vec4 over = base;
	if (use_over_texture) {
		over = texture(over_texture, uv_over);
	}

	// 权重来源由 multi_texture_mode 决定（契约 §4.1）
	float w;
	if (multi_texture_mode == 1) {
		// 1 = OverAlpha：over 贴图 α 当权重（bus.dif_over_dif_opac / weight.weight 的 over 变体）
		w = use_over_texture ? over.a : 0.0;
	} else if (multi_texture_mode == 2) {
		// 2 = MaskAlpha：独立遮罩图 α 当权重（bus.dif_spec.mask_dif_spec）；未绑定时不采样
		w = 0.0;
		if (use_mask_texture) {
			w = texture(mask_texture, uv).a;
		}
	} else {
		// 0 = VertexAlpha：顶点色 α 当权重（bus.dif.weight.dif* 地形/道路双纹理）
		// use_vertex_color=false 时 Godot 顶点色为白（COLOR.a = 1.0）；Converter 在该模式下必须写 COLOR 通道。
		w = vertex_color_alpha;
	}

	// 原版 lerp：mixed = tex0·(1−w) + tex1·w（w 先 clamp 到 0..1）
	vec3 mixed_rgb = mix(base.rgb, over.rgb, clamp(w, 0.0, 1.0));

	// 公共顶点色规则：vcol = clamp(COLOR.rgb * vertex_color_gain, 0, 1)
	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);

	// 原版 2·D·tex：2× 过亮系数由 Converter 设 vertex_color_gain=2.0 吸收
	ALBEDO = mixed_rgb * albedo_tint.rgb * vcol;
	// Converter：roughness = clamp(sqrt(2/(shininess+2)), 0.15, 0.95)
	ROUGHNESS = roughness;
	// Converter：specular_amount = clamp(luminance(mat.specular), 0, 1)，<0.02 取 0
	SPECULAR = specular_amount;
	METALLIC = metallic;
}
