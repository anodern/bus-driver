// hybrid 模式的原版天空穹顶：背景显示 sky_data 的 side/top 贴图，
// 而 Environment.Sky 仍是 PhysicalSkyMaterial（环境光/反射/IBL 来自 Godot 物理天空）。
//
// 该 mesh 是一个跟在相机上的大球（内表面可见）：方向 = 世界顶点位置 - 相机位置。
// depth_draw_never：不写深度，只做深度测试，因此地面/建筑正常遮挡它；
// fog_disabled：Godot 的指数雾按距离计算，若作用在 0.85×far 的穹顶上会把整片天涂成雾色，
//               原版天空盒本身几乎不受雾影响，所以这里关闭，改由 overcast_tint 近似。
shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never, fog_disabled, shadows_disabled, ambient_light_disabled;

uniform sampler2D side_texture : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D side_blend_texture : source_color, filter_linear_mipmap, repeat_disable;
uniform bool side_blend_enabled = false;
uniform float blend : hint_range(0.0, 1.0) = 0.0;
uniform float side_u_tiling = 4.0;
uniform float side_u_offset = 0.0;
uniform float horizon_v : hint_range(0.0, 1.0) = 0.213;
uniform float vertical_slope = 1.04;

uniform sampler2D top_texture : source_color, filter_linear_mipmap, repeat_disable;
uniform bool top_enabled = false;
uniform float top_angle_deg = 20.0;
uniform float top_feather_deg = 20.0;
uniform float top_radius_deg : hint_range(1.0, 89.0) = 75.0;
uniform float top_rotation_rad = 0.0;

uniform vec3 sky_tint = vec3(1.0, 1.0, 1.0);
uniform float sky_energy : hint_range(0.0, 4.0) = 0.56;
uniform vec4 overcast_tint : source_color = vec4(0.5, 0.5, 0.5, 1.0);
uniform float overcast : hint_range(0.0, 1.0) = 0.0;

uniform vec3 sun_direction = vec3(0.0, -0.95, -1.0);
uniform vec3 sun_color = vec3(1.0, 1.0, 1.0);
uniform float sun_energy : hint_range(0.0, 4.0) = 1.0;
uniform bool draw_sun = false;
uniform float sun_radius_deg = 1.1;
uniform float sun_glow = 0.35;

const float TWO_PI = 6.28318530718;

varying vec3 world_position;

void vertex() {
    world_position = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

vec2 side_uv(vec3 dir) {
    float u = atan(dir.z, dir.x) / TWO_PI + 0.5;
    u = fract(u * side_u_tiling + side_u_offset);
    float len_xz = length(dir.xz);
    float t = dir.y / max(len_xz, 0.0001);
    float v = horizon_v + vertical_slope * t;
    return vec2(u, clamp(v, 0.0, 1.0));
}

vec3 sample_side(vec3 dir) {
    vec2 uv = side_uv(dir);
    vec3 base = texture(side_texture, uv).rgb;
    if (side_blend_enabled) {
        vec3 over = texture(side_blend_texture, uv).rgb;
        base = mix(base, over, clamp(blend, 0.0, 1.0));
    }
    return base;
}

vec2 top_uv(vec3 dir) {
    float zenith = acos(clamp(dir.y, -1.0, 1.0));
    float radius = clamp(zenith / radians(top_radius_deg), 0.0, 1.0);
    float len_xz = length(dir.xz);
    vec2 planar = len_xz > 0.0001 ? dir.xz / len_xz : vec2(0.0);
    float c = cos(top_rotation_rad);
    float s = sin(top_rotation_rad);
    planar = vec2(c * planar.x - s * planar.y, s * planar.x + c * planar.y);
    return vec2(0.5) + planar * (0.5 * radius);
}

float top_alpha(vec3 dir) {
    float elevation = degrees(asin(clamp(dir.y, -1.0, 1.0)));
    return smoothstep(top_angle_deg, top_angle_deg + top_feather_deg, elevation);
}

vec3 sun_contribution(vec3 dir) {
    if (!draw_sun) {
        return vec3(0.0);
    }
    vec3 to_sun = normalize(-sun_direction);
    float cos_angle = clamp(dot(dir, to_sun), -1.0, 1.0);
    float angle = acos(cos_angle);
    float radius = radians(sun_radius_deg);
    float disk = 1.0 - smoothstep(radius * 0.82, radius, angle);
    // 背向太阳的半球 cos_angle<0，而 pow(负底数, ...) 在 GLSL 里未定义（实测驱动返回 NaN，
    // 会把整片背光天空渲染成纯黑）；先把底数 clamp 到 0，太阳盘/光晕的可见结果不变。
    float halo = pow(max(cos_angle, 0.0), 256.0) * sun_glow;
    return sun_color * (disk * 6.0 + halo) * sun_energy;
}

void fragment() {
    vec3 dir = normalize(world_position - CAMERA_POSITION_WORLD);
    vec3 color = sample_side(dir);
    if (top_enabled) {
        float a = top_alpha(dir);
        if (a > 0.001) {
            color = mix(color, texture(top_texture, top_uv(dir)).rgb, a);
        }
    }

    color *= sky_tint * sky_energy;
    color += sun_contribution(dir);
    color = mix(color, overcast_tint.rgb, clamp(overcast, 0.0, 1.0));
    ALBEDO = max(color, vec3(0.0));
}
