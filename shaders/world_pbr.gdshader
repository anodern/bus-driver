shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

uniform sampler2D albedo_texture : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D normal_texture : hint_normal, filter_linear_mipmap, repeat_enable;
uniform vec4 albedo_color : source_color = vec4(1.0);
uniform float roughness : hint_range(0.0, 1.0) = 0.75;
uniform float metallic : hint_range(0.0, 1.0) = 0.0;
uniform bool use_alpha_smoothness = false;
uniform float alpha_scissor : hint_range(0.0, 1.0) = 0.5;
uniform bool use_alpha_cutout = false;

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
