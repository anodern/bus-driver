shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D normal_texture : hint_normal, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 albedo_color : source_color = vec4(1.0);
uniform float roughness : hint_range(0.0, 1.0) = 0.75;
uniform float metallic : hint_range(0.0, 1.0) = 0.0;
uniform bool use_alpha_smoothness = false;
uniform float alpha_scissor : hint_range(0.0, 1.0) = 0.5;
uniform bool use_alpha_cutout = false;
uniform bool use_depth_bias = false;
uniform float depth_bias : hint_range(0.0, 0.05) = 0.002;

void vertex() {
	if (use_depth_bias) {
		// Push decal geometry slightly along the surface normal so it wins the depth
		// test against coplanar road geometry without modifying the source mesh.
		vec3 world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
		vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
		world_pos += world_normal * depth_bias;
		VERTEX = (inverse(MODEL_MATRIX) * vec4(world_pos, 1.0)).xyz;
	}
}

void fragment() {
	vec4 tex = texture(albedo_texture, UV);
	ALBEDO = tex.rgb * albedo_color.rgb;
	ROUGHNESS = use_alpha_smoothness ? clamp(1.0 - tex.a, 0.04, 1.0) : roughness;
	METALLIC = metallic;

	if (textureSize(normal_texture, 0).x > 0) {
		NORMAL_MAP = texture(normal_texture, UV).rgb;
		NORMAL_MAP_DEPTH = 1.0;
	}

	if (use_alpha_cutout) {
		ALPHA_SCISSOR_THRESHOLD = alpha_scissor;
		ALPHA = tex.a * albedo_color.a;
	}
}
