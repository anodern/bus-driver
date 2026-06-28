shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

uniform sampler2D water_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 albedo_color : source_color = vec4(1.0);
uniform vec4 shallow_color : source_color = vec4(0.53, 0.86, 0.84, 1.0);
uniform vec4 deep_color : source_color = vec4(0.02, 0.18, 0.20, 1.0);
uniform float texture_strength : hint_range(0.0, 1.0) = 0.28;
uniform float far_fade_start = 180.0;
uniform float far_fade_end = 900.0;

varying vec3 world_position;

void vertex() {
	world_position = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	float camera_distance = distance(CAMERA_POSITION_WORLD, world_position);
	float far_fade = smoothstep(far_fade_start, far_fade_end, camera_distance);
	float lod = mix(0.0, 5.5, far_fade);
	vec3 tex = textureLod(water_texture, UV, lod).rgb;
	float water_mask = clamp(dot(tex, vec3(0.3333)), 0.0, 1.0);

	vec3 textured_water = mix(deep_color.rgb, shallow_color.rgb, water_mask);
	vec3 calm_water = mix(deep_color.rgb, shallow_color.rgb, 0.32);
	vec3 near_color = mix(calm_water, textured_water, texture_strength);
	vec3 far_color = mix(deep_color.rgb, calm_water, 0.45);

	ALBEDO = mix(near_color, far_color, far_fade) * albedo_color.rgb;
	ROUGHNESS = mix(0.16, 0.42, far_fade);
	SPECULAR = 0.65;
	METALLIC = 0.0;
}
