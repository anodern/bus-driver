// 原版天空盒（sky_data.def 的 side/top 双贴图）→ Godot Sky shader。
//
// 观感目标（相对原版 sky 网格）：
//   · side：等距柱状/柱面投影铺满地平线以上，仰望时纵向采样逐渐压到贴图顶部；
//   · top ：天顶圆盘叠加，按仰角羽化（原版顶盖 mesh 的外圈 alpha=0、内圈 alpha=1）；
//   · 整体再乘 sun_data 的 skybox 色 tint 与一个能量系数（原版是顶点色 ×2 × 光照）。
//
// 关键标定：sky_data 的 DDS 在 DdsFile 读取时统一做了垂直翻转（原版 OpenGL 底行在上），
// 因此 Godot 贴图空间的 v=0 是原版贴图的底行。sky0.dds 实测：
//   原版 v=0.00 天顶蓝、v=0.79 地平线灰带、v=1.00 地平线以下的暗带；
//   Godot v=0.21 地平线灰带、v=0.80 天顶附近、v=1.00 原版天顶蓝。
// 所以默认 horizon_v=0.213、vertical_slope=1.04 来自原版 skybox.pmg 侧面带的
// “v 随 tan(仰角) 线性变化”实测（y=+7.0 → v_orig=0.20，y=-2.488 → v_orig=0.995）。
shader_type sky;

// —— 侧面全景 ——
uniform sampler2D side_texture : source_color, filter_linear_mipmap, repeat_disable;
// 可选的第二张侧贴图（原版 bus.sky.fx 的 texture_over），两张按 blend 混合。
uniform sampler2D side_blend_texture : source_color, filter_linear_mipmap, repeat_disable;
uniform bool side_blend_enabled = false;
uniform float blend : hint_range(0.0, 1.0) = 0.0;
// 水平环绕：4.0 = 原版 skybox.pmg 侧面带的真实 UV 走向（每 90° 重复一次这张 1024x512 贴图）；
// 1.0 = 把整张贴图当作 360° 全景（观感会更“一张大云图”，仅作对比/回退）。
uniform float side_u_tiling = 4.0;
uniform float side_u_offset = 0.0;
// Godot 贴图空间（已垂直翻转）中地平线所在的 v。
uniform float horizon_v : hint_range(0.0, 1.0) = 0.213;
// v 对 tan(仰角) 的斜率（原版侧面带实测约 1.04）。
uniform float vertical_slope = 1.04;

// —— 顶部盖片 ——
uniform sampler2D top_texture : source_color, filter_linear_mipmap, repeat_disable;
uniform bool top_enabled = false;
// 顶盖开始出现的仰角（度）与羽化宽度（度）。原版 mesh：外圈约 21°，内圈约 40°。
uniform float top_angle_deg = 20.0;
uniform float top_feather_deg = 20.0;
// 顶贴图边缘对应的天顶角（度）：越小，圆盘纹理越“放大”。
uniform float top_radius_deg : hint_range(1.0, 89.0) = 75.0;
uniform float top_rotation_rad = 0.0;

// —— 色调 / 能量 ——
// sun_data 的 skybox 色 / 255，线性乘子（故意不加 source_color）。
uniform vec3 sky_tint = vec3(1.0, 1.0, 1.0);
// 原版天空的 2·vertexColor·ambient 折算后的整体能量。
uniform float sky_energy : hint_range(0.0, 4.0) = 0.56;
// 可选：用雾色压暗/去饱和天空（hybrid 穹顶无法吃 Environment 雾时由 C# 设置）。
uniform vec4 overcast_tint : source_color = vec4(0.5, 0.5, 0.5, 1.0);
uniform float overcast : hint_range(0.0, 1.0) = 0.0;

// —— 太阳盘（原版太阳模型 /model/flare/sun.pmd 的几何替代）——
// sun_direction 是 sun_data 的“光线传播方向”，太阳在 -sun_direction。
uniform vec3 sun_direction = vec3(0.0, -0.95, -1.0);
uniform vec3 sun_color = vec3(1.0, 1.0, 1.0);
uniform float sun_energy : hint_range(0.0, 4.0) = 1.0;
uniform bool draw_sun = false;
uniform float sun_radius_deg = 1.1;
uniform float sun_glow = 0.35;

const float TWO_PI = 6.28318530718;

// 侧面带：u 环向，v 由仰角的正切线性映射（与原版侧面网格的 UV 走向一致）。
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

// 顶盖：天顶为 (0.5,0.5)，按天顶角线性放大到贴图边缘。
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

vec3 evaluate_sky(vec3 dir) {
    vec3 color = sample_side(dir);
    if (top_enabled) {
        float a = top_alpha(dir);
        if (a > 0.001) {
            color = mix(color, texture(top_texture, top_uv(dir)).rgb, a);
        }
    }

    color *= sky_tint * sky_energy;

    // 太阳盘只在背景 pass 画；写进 radiance cubemap 会把太阳烙进环境反射。
    if (!AT_CUBEMAP_PASS) {
        color += sun_contribution(dir);
    }

    color = mix(color, overcast_tint.rgb, clamp(overcast, 0.0, 1.0));
    return max(color, vec3(0.0));
}

void sky() {
    COLOR = evaluate_sky(EYEDIR);
}
