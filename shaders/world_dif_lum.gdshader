shader_type spatial;
render_mode cull_back, diffuse_burley;

// bus.dif_lum: texture alpha is a luminance mask, not a cutout mask.
// final_rgb = mix(lit * base, base, alpha); opacity = diffuse.a * alpha
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 albedo_color : source_color = vec4(1.0);
uniform bool use_alpha_cutout = false;
uniform float alpha_scissor : hint_range(0.0, 1.0) = 0.01;
uniform float emissive_boost : hint_range(0.0, 4.0) = 2.0;

void fragment() {
	vec4 tex = texture(albedo_texture, UV);
	vec3 base = tex.rgb * albedo_color.rgb;
	float lum = tex.a;
	float opacity = lum * albedo_color.a;

	// Split into lit albedo and emissive so high-lum texels self-illuminate.
	ALBEDO = base * (1.0 - lum);
	EMISSION = base * lum * emissive_boost;
	ROUGHNESS = 1.0;
	METALLIC = 0.0;

	if (use_alpha_cutout) {
		ALPHA_SCISSOR_THRESHOLD = alpha_scissor;
		ALPHA = opacity;
	}
}
