using Godot;
using BusDriver.Core.fs;

namespace BusDriver;

/// <summary>
/// Scene-level material parameters shared by the shader conversion layer:
/// current sun/sky preset (from <c>sun_data.def</c>/<c>sky_data.def</c>) and day/night blending.
/// </summary>
public static class MaterialGlobals {
    /// <summary>Default = <c>sun0 city_day_clear</c> from the shipped data.</summary>
    public static SunDef Sun { get; private set; } = new() {
        Ambient = [143, 143, 124],
        Diffuse = [255, 255, 255],
        Specular = [300, 300, 300],
        Environment = [255, 255, 255],
        Direction = [0f, -0.95f, -1f],
    };

    /// <summary>Default = <c>sky00 clear</c> from the shipped data.</summary>
    public static SkyDef Sky { get; private set; } = new() {
        Name = "clear",
        FogColor = [140, 133, 154],
        FogDensity = 0.0015f,
    };

    /// <summary>0 = fully lit by day, 1 = fully self-illuminated (night).</summary>
    public static float NightBlend { get; set; } = 1f;

    /// <summary>Global multiplier for the emissive family (original 2× luminance term lives in the shader).</summary>
    public static float EmissionEnergyCalibration { get; set; } = 1f;

    /// <summary>
    /// Vehicle paint-job body colour (linear, from the <c>paint_job</c> unit's <c>base_color</c>).
    /// The pbr_surface_env shader multiplies it into every material whose effect advertises a paint
    /// mask (<see cref="BusDriver.Core.fs.MaterialSpec.Paint"/>, e.g. <c>eut2.dif.spec.add.env.paint</c>);
    /// a material's own <c>tint</c> still wins when present. Vehicle loaders set this before building
    /// their materials and reset it to <see cref="Vector3.One"/> afterwards.
    /// </summary>
    public static Vector3 PaintColor { get; set; } = Vector3.One;

    /// <summary>
    /// Street lamps / vehicle lights switch, driven by <c>sun_data.def</c>'s "lamps" column
    /// (<see cref="SunDef.Lamps"/>). Set by <c>EnvironmentLighting</c>; readable by world/vehicle light
    /// spawners so they only create light nodes when the preset expects them.
    /// </summary>
    public static bool LampsOn { get; set; }

    public static void SetSunSky(SunDef sun, SkyDef sky) {
        Sun = sun;
        Sky = sky;
    }

    /// <summary>Material environment tint = sun environment colour (0–255+, over-bright allowed) × env_factor.</summary>
    public static Vector3 EnvironmentTint(float[]? envFactor) {
        float r = Sun.Environment.Length > 0 ? Sun.Environment[0] / 255f : 1f;
        float g = Sun.Environment.Length > 1 ? Sun.Environment[1] / 255f : 1f;
        float b = Sun.Environment.Length > 2 ? Sun.Environment[2] / 255f : 1f;
        if (envFactor is { Length: >= 3 }) {
            r *= envFactor[0];
            g *= envFactor[1];
            b *= envFactor[2];
        }
        return new Vector3(r, g, b);
    }
}
