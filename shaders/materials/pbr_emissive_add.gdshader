// pbr_emissive_add.gdshader — P2：bus.dif_lum.add（加色自发光，原版 x_xxxxx_add.rs）
// 与 pbr_emissive 共用同一片元公式（贴图 α 是"亮度掩码"），差别只有原版 .add 变体的渲染状态：
//   depth { func: less, write: false } + blend { src: src_alpha, dst: one }（x_xxxxx_add.rs），
//   fragment 输出 α = COLOR0.a · tex.a，因此 α≈0 的区域贡献为 0（不会画出不透明黑底）。
// 背景（2026-10-22）：车站地面牌 ground_sign_*_active.pmd 的 bus.dif_lum.add 材质此前归到
// pbr_emissive（不透明、depth_draw_opaque），贴图的 α=0 黑底被画成整块黑面，激活车站停车区域发黑。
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

// ===== 族专属 uniform（契约 §3.2）=====
uniform float emission_gain = 1.0;   // 自发光分支 1×（原版 dif_lum 的 2× 只作用于受光项）
uniform float night_blend = 1.0;     // 0=全受光，1=全自发光（昼夜过渡）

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

	// 契约 §3.1：受光族原版 color = 2·D·tex + S，D = COLOR0·light；0x7F=0.5 表示中性 1.0，
	// 白顶点在原版就是 2.0。不钳位以保留 HDR 加色亮度（钳位会让发光牌比原版暗一半）。
	vec3 vcol = use_vertex_color ? vertex_color_rgb * vertex_color_gain : vec3(1.0);
	float va = use_vertex_color ? vertex_color_alpha : 1.0;

	// 贴图 α = 亮度掩码（不是透明度）。原版 dif_lum.add 没有昼夜门控：白天掩码区也直接
	// 输出贴图原色（x_xxxxx_add.rs + dif_lum/arb2.fp），故这里不再乘 night_blend，否则
	// 白天发光面变成"只受光"的暗色（2026-10-22 车站停车区/箭头面发淡反馈）。
	float lum = clamp(tex.a, 0.0, 1.0);

	// 原版 arb2.fp（dif_lum）：TEX R0=tex; R1=tex·v.diffuse; R1.xyz=2·R1+S;
	// R0=mix(R1, tex, tex.a) —— 自发光项直接取贴图原色，不乘 COLOR0（顶点色只参与
	// 受光项与 α）。车站地面牌的竖面 COLOR0=0x000000，乘上去会把"STOP POLICE"
	// 橙色灯箱整个乘黑；关闭 Use Vertex Color 变亮的正是这一项（用户反馈 m01922）。
	ALBEDO = tex.rgb * albedo_tint.rgb * vcol * (1.0 - lum);
	// emission_energy 是契约 §2 的全局校准：0 表示未设置，按 1.0 处理，保持族默认自发光
	float global_emission = emission_energy > 0.0 ? emission_energy : 1.0;
	EMISSION = tex.rgb * albedo_tint.rgb * lum * emission_gain * global_emission;

	ROUGHNESS = roughness;
	SPECULAR = specular_amount;
	METALLIC = metallic;

	// 原版 .add 变体：result.color.w = COLOR0.a · tex.a，直接作为 src_alpha/one 混合的 src 因子
	ALPHA = tex.a * albedo_tint.a * va;

	// bus.dif_lum 的 .a 变体：alpha test gequal 0.05（α 同时是亮度掩码，只在镂空变体启用）。
	// 不能用 ALPHA_SCISSOR_THRESHOLD（shader 级静态开关会强制不透明管线、破坏 blend_add），
	// 按契约 §2 的推荐写法用 discard 保持加色混合。
	if (use_alpha_cutout && ALPHA < alpha_scissor) {
		discard;
	}
}
