shader_type spatial;
render_mode unshaded, cull_back;

uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec4 albedo_color : source_color = vec4(1.0);
uniform bool use_alpha_cutout = false;
uniform float alpha_scissor : hint_range(0.0, 1.0) = 0.5;

void fragment() {
    vec4 tex = texture(albedo_texture, UV);
    ALBEDO = tex.rgb * albedo_color.rgb;

    if (use_alpha_cutout) {
        ALPHA_SCISSOR_THRESHOLD = alpha_scissor;
        ALPHA = tex.a * albedo_color.a;
    }
}
