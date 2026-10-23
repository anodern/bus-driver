// pbr_decal_add.gdshader — P1 第二批 D1：受光加色贴花（夜间光池 / 灯下光斑 / 投影光斑）
// 原版族：bus.dif.add / bus.dif_spec.add / bus.dif_opac.add.env 等 .add 变体
//   原版公式：color = 2·D·tex + S，α = COLOR0.a·tex.a
//   原版状态：blend(src_alpha, one)（加色）+ depth{write:false, offset:true}，再套 exp² 雾
// Godot 4.6 移植：保留 PBR 受光（diffuse_burley / specular_schlick_ggx，不用 unshaded），
//   blend_add + depth_draw_never；深度偏移见 use_depth_bias（写法同 pbr_decal_over.gdshader）。
shader_type spatial;
render_mode blend_add, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx;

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
// 本族不使用 use_alpha_cutout / alpha_scissor / emission_energy（始终走 add 混合）。
// 加色亮度靠 HDR 输出 + Bloom（同 unlit_add），不额外声明 hdr_gain（契约 §4.2 未列）。

varying vec3 world_pos;
varying vec3 vertex_color_rgb;
varying float vertex_color_alpha;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_rgb = COLOR.rgb;
	vertex_color_alpha = COLOR.a;

	if (use_depth_bias) {
		// 契约 §2：沿世界法线推 depth_bias 米，再转回模型空间写 VERTEX（等价原版 polygon offset）
		vec3 world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
		vec3 biased_world_pos = world_pos + world_normal * depth_bias;
		VERTEX = (inverse(MODEL_MATRIX) * vec4(biased_world_pos, 1.0)).xyz;
	}
}

void fragment() {
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	// 契约 §3.1：原版受光族 color = 2·D·tex + S，D = COLOR0·light。0x7F=0.5 表示中性 1.0，
	// 所以 COLOR0×2 可能 >1（白顶点 = 原版 2.0）。不钳位才能保住原版的 HDR 加色亮度与 Bloom；
	// 钳到 1 会让高亮贴花（车站停车区、灯下光斑）比原版暗一半，看起来"发淡"。
	vec3 vcol = use_vertex_color ? vertex_color_rgb * vertex_color_gain : vec3(1.0);
	float va = use_vertex_color ? vertex_color_alpha : 1.0;

	// 原版 2·D·tex（受光项在这里，光照由 Godot 的 ALBEDO 管线完成）
	ALBEDO = tex.rgb * albedo_tint.rgb * vcol;
	// 原版 α = COLOR0.a·tex.a；blend_add 下 Godot 为 src·src_alpha + dst，与原版一致
	ALPHA = tex.a * albedo_tint.a * va;

	ROUGHNESS = roughness;
	SPECULAR = specular_amount;
	METALLIC = metallic;
}
