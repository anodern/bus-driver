// scs_eut2_surface.gdshader — SCS ETS2-era "eut2" 受光表面族（Scania TDS 2012 数据包）
//   覆盖 automats 中的 eut2.dif.spec、eut2.dif.spec.shadow、eut2.dif.spec.add.env[.paint|.nofresnel]、
//   eut2.building.add.env.day 等"漫反射 + 独立镜面 + 烘焙环境反射"的材质。
//
// 原版（eut2 前 PBR 光照模型）：
//   color = tex · diffuse · AO(顶点色) + specular · LIT(N·H, shininess) + f · env_factor · environment · cube(R)
//   f     = 1（*.nofresnel 变体）或 sat((1 - N·V)·fresnel_scale + fresnel_bias)（其余 add.env 变体）
//   顶点色是烘进 PMG 的灰度 AO（0..128，不是 1.0 基准），因此 gain 仍取 2 把 0.5 档还原成 1.0；
//   这一点与 bus 族"2·D·tex"里的常数 2 只是数值相同、来源不同（bus 无 AO）。
//
// Godot 4.8 移植：漫反射/高光走 Godot 的 Burley+Schlick，环境项直接采样材质自带的
//   /material/environment/vehicle_reflection.tobj 立方图（eut2 材质的 env_factor 逐材质给出强度），
//   不依赖 Sky/ReflectionProbe；add_ambient=1 的材质额外补一点环境光，避免背光面死黑。
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx, depth_draw_opaque;

// ===== 公共 uniform（与 shaders/materials 其它族同名同义）=====
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 albedo_tint = vec4(1.0);
uniform bool use_vertex_color = true;
uniform float vertex_color_gain = 2.0;
uniform bool use_alpha_cutout = false;
uniform float alpha_scissor = 0.05;
uniform bool use_planar_uv = false;
uniform vec2 uv_scale = vec2(1.0);
uniform float roughness = 0.85;
uniform float specular_amount = 0.0;
uniform float metallic = 0.0;

// ===== eut2 族专属 uniform =====
uniform bool use_paint = false;          // .paint 变体：base.a 是车漆遮罩
uniform bool use_specular_mask = true;   // 原版 dif_spec 公式 tex.a·S：base.a 同时是高光遮罩
uniform vec3 paint_color = vec3(1.0);          // 车漆涂装 base_color（paint_job/*.sii）
uniform bool use_env = false;
uniform samplerCube env_cube : source_color, filter_linear_mipmap;
uniform vec3 env_factor = vec3(1.0);           // sun_data.environment/255 × .mat env_factor
uniform bool use_nofresnel = false;
uniform float fresnel_scale = 0.5;
uniform float fresnel_bias = 0.05;
uniform float env_strength = 0.45;          // 立方图在 LDR 场景下的强度标定（原版是 HDR 反射）
uniform bool use_add_ambient = false;
uniform vec3 ambient_color = vec3(1.0);
uniform float ambient_gain = 0.03;

varying vec3 world_pos;
varying vec3 vertex_color_rgb;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vertex_color_rgb = COLOR.rgb;
}

void fragment() {
	vec2 uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	vec4 tex = texture(albedo_texture, uv);

	// 视空间法线/视线方向（片元阶段 NORMAL 为视空间法线，-VERTEX 为表面指向相机）。
	vec3 N = normalize(NORMAL);
	vec3 V = normalize(-VERTEX);
	float ndv = clamp(dot(N, V), 0.0, 1.0);

	// PMG 顶点色是烘焙 AO（D3DCOLOR 逐字节 /255 后 0..0.5 档），gain 还原到 1.0 基准。
	vec3 vcol = use_vertex_color ? clamp(vertex_color_rgb * vertex_color_gain, 0.0, 1.0) : vec3(1.0);

	vec3 base = tex.rgb * albedo_tint.rgb * vcol;
	// 车漆：painted = base·paint_color，按 base.a 作漆面遮罩混合（非 paint 材质 use_paint=false）
	ALBEDO = mix(base, base * paint_color, use_paint ? tex.a : 0.0);

	// 原版 dif_spec 公式 2·D·tex + tex.a·S：base.a 是"可上漆/可反光"遮罩（车漆 mask、建筑玻璃区）。
	// tex.a≈0 的格栅/塑料件因此保持哑光；遮罩区把 roughness 拉到镜面档。
	float spec_mask = use_specular_mask ? tex.a : 1.0;
	ROUGHNESS = use_specular_mask ? mix(roughness, min(roughness, 0.1), spec_mask) : roughness;
	SPECULAR = specular_amount * spec_mask;
	METALLIC = metallic;

	if (use_alpha_cutout) {
		ALPHA = tex.a;
		ALPHA_SCISSOR_THRESHOLD = alpha_scissor;
	}

	// 环境反射项：f · env_factor · cube(R) · specular。f=1（nofresnel）或线性 Fresnel（其余 add.env 族）。
	// 立方图按 shininess→roughness 选 mip：高光越散，反射越模糊；环境项同时受镜面强度调制。
	vec3 env = vec3(0.0);
	if (use_env) {
		vec3 R_view = reflect(-V, N);
		vec3 R_world = (INV_VIEW_MATRIX * vec4(R_view, 0.0)).xyz;
		float fresnel = use_nofresnel ? 1.0 : clamp((1.0 - ndv) * fresnel_scale + fresnel_bias, 0.0, 1.0);
		float env_lod = clamp(roughness * 6.0, 0.0, 7.0);
		vec3 reflected = textureLod(env_cube, normalize(R_world), env_lod).rgb;
		env = fresnel * env_factor * reflected * specular_amount * (1.0 - roughness * 0.8) * env_strength;
	}
	// add_ambient 只抬升掠射/背光面（避免整体发灰），并随视角衰减。
	vec3 ambient = use_add_ambient
		? ambient_color * ambient_gain * (1.0 - ndv) * ndv
		: vec3(0.0);
	EMISSION = env + ambient;
}
