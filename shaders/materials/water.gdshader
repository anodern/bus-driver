// water.gdshader — P0 S6：bus.water（海 / 河水面，地形材质索引 29/30）
// 原版公式（water/arb2.vp,fp）：
//   顶点：nearCol = D·water_color，horizonCol = D·horizon_color，waterFactor = clamp((z_es+far)/(far-near),0,1)
//   片元：N = tex(texture_normal, uvGen)·2-1；R = V_world - 2·N·(N·V_world)
//         color = mix(horizonCol, nearCol + cube(texture_reflection, R), waterFactor)
// Godot 4.6 移植：法线扰动写 NORMAL（世界噪声法线转视空间）；视距三段色用视空间深度；
//   默认用 Godot Sky/Probe/SSR 反射（不采样立方图），use_legacy_env=true 才用原版预烘焙 water_reflection。
//   不透明，不读屏幕/深度纹理（P0）。
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx, depth_draw_opaque;

// ===== 公共 uniform（契约 §2，名字/默认值逐字一致）=====
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 albedo_tint : source_color = vec4(1.0);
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

// ===== 族专属 uniform（契约 §3.4；legacy 反射复用 §3.1 的开关）=====
uniform sampler2D water_normal : hint_normal, filter_linear_mipmap, repeat_enable;
uniform vec3 water_color = vec3(0.2, 0.4, 0.3);       // aux[2]，ocean=0.2,0.4,0.3
uniform vec3 horizon_color = vec3(0.8, 1.0, 1.0);     // aux[3]
uniform vec2 near_far = vec2(100.0, 1700.0);          // aux[1]：近/远距离
uniform vec2 water_uv_scale = vec2(100.0);            // aux[0]：UV 平铺（ocean 100，river 15）
uniform float normal_strength = 1.0;
uniform float flow_speed = 0.0;                       // 0=静止（保留原版平静水面）
uniform float water_roughness = 0.12;
uniform bool use_legacy_env = false;
uniform samplerCube legacy_reflection : filter_linear_mipmap;
uniform vec3 environment_tint = vec3(1.0);
uniform float fresnel_scale = 0.5;
uniform float fresnel_bias = 0.05;
// 本族不使用 albedo_texture / use_vertex_color / use_alpha_cutout / alpha_scissor /
// use_depth_bias / depth_bias / roughness / specular_amount / metallic / emission_energy。

varying vec3 world_pos;   // 世界坐标：平面 UV + legacy 反射的世界空间反射向量

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	// 公共 UV 规则 + water aux[0] 平铺
	vec2 base_uv = use_planar_uv ? world_pos.xz / max(uv_scale, vec2(0.0001)) : UV;
	// flow_speed=0 时保持原版平静水面；>0 时双轴缓慢滚动（UV/秒）
	vec2 flow = TIME * flow_speed * vec2(0.02, 0.013);
	vec2 water_uv = base_uv * water_uv_scale + flow;

	// 原版 water：法线图 x2-1 解码并按 normal_strength 扰动，世界噪声法线 → 视空间写 NORMAL
	vec3 n2 = texture(water_normal, water_uv).rgb * 2.0 - 1.0;
	vec3 wn = normalize(vec3(n2.x * normal_strength, 1.0, n2.y * normal_strength));
	NORMAL = normalize((VIEW_MATRIX * vec4(wn, 0.0)).xyz);

	// 片元 VERTEX 是视空间坐标 → view_depth 直接取 -VERTEX.z（原版 fog_coord 同源）
	float view_depth = -VERTEX.z;
	// 原版 aux[1] near/far 三段色：近处水色 → 远处地平线色
	float depth_factor = smoothstep(near_far.x, near_far.y, view_depth);
	ALBEDO = mix(water_color, horizon_color, depth_factor) * albedo_tint.rgb;

	// 原版无 PBR 高光；Godot 用低 roughness + 高 specular 让方向光在水面产生真实太阳高光
	ROUGHNESS = water_roughness;
	SPECULAR = 0.9;
	METALLIC = 0.0;

	// 原版反射项：f·environment·cube(R)，且只在非远距离处混合（契约 §3.4）。
	// 默认 use_legacy_env=false → 不采样立方图，改用 Godot 环境反射。
	vec3 legacy_env = vec3(0.0);
	if (use_legacy_env) {
		vec3 V_world = normalize(world_pos - CAMERA_POSITION_WORLD);   // 眼 → 表面
		// 原版世界空间镜面反射：R = V - 2·N·(N·V)
		vec3 R_world = V_world - 2.0 * wn * dot(wn, V_world);
		float ndv = clamp(dot(wn, -V_world), 0.0, 1.0);
		float fresnel = clamp((1.0 - ndv) * fresnel_scale + fresnel_bias, 0.0, 1.0);
		vec3 cube = texture(legacy_reflection, normalize(R_world)).rgb;
		legacy_env = fresnel * environment_tint * cube * (1.0 - depth_factor);
	}
	EMISSION = legacy_env;
}
