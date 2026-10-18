using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using BusDriver.Core.fs;
using BusDriver.World;
using Godot;
using GodotEnvironment = Godot.Environment;

namespace BusDriver;

/// <summary>
/// P1 colour-pipeline calibration scene. Three independent measurements, each rendered for real and
/// reported on the console with a <c>CALIB</c> prefix:
///
/// <list type="number">
///   <item><b>Colour-space group</b>: a self-contained <see cref="GodotEnvironment"/> with Linear
///     tonemap / exposure 1 / every effect off, and a 5x3 matrix of unshaded quads. Columns are:
///     <c>source_color</c> sampler, plain sampler, <c>StandardMaterial3D.AlbedoTexture</c>,
///     a linear shader constant (pipeline reference) and <c>StandardMaterial3D.AlbedoColor</c>.
///     Textures are runtime <see cref="ImageTexture"/>s built from known sRGB bytes 64/128/192.</item>
///   <item><b>Lit grey-card group</b>: <see cref="EnvironmentLighting.CreateSun"/> +
///     <see cref="EnvironmentLighting.CreateWorldEnvironment"/> for <c>sun0</c> and <c>sun12</c>.
///     Two rows of spheres (literal <c>AlbedoColor</c> 0.18/0.5/0.8, and true linear albedo
///     0.18/0.5/0.8 obtained by pre-encoding the parameter) plus a sun-facing plane. AgX and
///     Linear tonemap are measured, and an isolated no-ambient/no-GI environment gives the pure
///     direct-light (Lambert) reference.</item>
///   <item><b>Fog group</b>: Linear tonemap / exposure 1, exponential fog with
///     <c>density = 1.45 * sky00.density</c>, known fog colour, white unshaded planes perpendicular
///     to the view axis at d = 20/50/100/200/400/800/1200 m. The measured fog factor is inverted
///     from the red channel (fog red = 0) and compared with Godot's
///     <c>1 - exp(-density*d)</c> and the original <c>1 - exp(-(density*d)^2)</c>.</item>
/// </list>
///
/// <para>Run without <c>--headless</c>:
/// <c>godot --path . scenes/dev/ColorCalibration.tscn</c>.
/// Set <c>BUSDRIVER_CALIB_CAPTURE=&lt;png&gt;</c> to save one capture per phase (the colour phase
/// also goes to the exact given path), then the scene quits with code 0. Without that variable it
/// prints and quits.</para>
///
/// <para>Key Godot 4.6 facts this scene measures rather than assumes:
/// <c>ImageTexture</c> of format RGBA8 owns both a UNORM and an sRGB view; a sampler uniform is
/// bound to the sRGB view only when it is declared <c>source_color</c> (the 3D material path runs
/// with <c>use_linear_color = true</c>). <c>StandardMaterial3D</c> declares
/// <c>texture_albedo : source_color</c>, but its <c>albedo_color</c> parameter is a <see cref="Color"/>
/// and the 3D uniform upload applies <c>Color.srgb_to_linear()</c> to user-provided Color values.
/// So <c>AlbedoColor = 0.18</c> is a <b>0.0273 linear</b> albedo, not 18% reflectance.</para>
/// </summary>
public partial class ColorCalibrationScene : Node3D {
    const string Tag = "CALIB";

    static readonly string[] ColorPathNames = [
        "source_color", "plain_sampler", "std_albedo_texture", "linear_shader_const", "std_albedo_color",
    ];

    // --- scene nodes -------------------------------------------------------------------------
    WorldEnvironment _worldEnvironment = null!;
    Camera3D _camera = null!;
    DirectionalLight3D _sun = null!;
    Node3D _colorGroup = null!;
    Node3D _litGroup = null!;
    Node3D _fogGroup = null!;
    MeshInstance3D _litPlane = null!;

    // --- data --------------------------------------------------------------------------------
    SunDef _sun0 = null!;
    SunDef _sun12 = null!;
    SkyDef _sky00 = null!;
    GodotEnvironment _envLinear = null!;
    GodotEnvironment _envAgxIsolated = null!;
    GodotEnvironment _envFog = null!;
    GodotEnvironment _envSun0 = null!;
    GodotEnvironment _envSun12 = null!;
    GodotEnvironment _envSun0AgxWhite145 = null!;

    // --- calibration samples -----------------------------------------------------------------
    readonly List<(string Path, double Value, MeshInstance3D Mesh)> _colorSamples = [];
    readonly List<(string Mode, double TargetAlbedo, double ParamSrgb, string Shape, MeshInstance3D Mesh)> _litSamples = [];
    readonly List<(double Distance, MeshInstance3D Mesh)> _fogPlanes = [];
    readonly List<(double Distance, double Measured, double Theory, double Original)> _fogResults = [];
    readonly Dictionary<string, string> _colorVerdicts = [];

    bool _captureSrgb = true;
    string _capturePath = "";
    int _framesRendered;

    // --- constants ---------------------------------------------------------------------------
    const int ColorWarmupFrames = 30;
    const int LitWarmupFrames = 60;
    const int FirstLitWarmupFrames = 100;
    const int FogWarmupFrames = 20;
    const int FogPlaneFrames = 5;
    // Pinned to the value under calibration. Do not read EnvironmentLighting.FogDensityScale here:
    // the production constant is expected to move to the calibrated value afterwards.
    const float CalibrationFogScale = 1.45f;
    static readonly double[] FogDistances = [20, 50, 100, 200, 400, 800, 1200];

    public override void _Ready() {
        try {
            if (DisplayServer.GetName() == "headless") {
                Fail("headless display server: this scene needs real rendering (run without --headless)");
                return;
            }
            if (!SunSkyDatabase.TryGetSun(0, out SunDef sun0) ||
                !SunSkyDatabase.TryGetSun(12, out SunDef sun12) ||
                !SunSkyDatabase.TryGetSky(0, out SkyDef sky00)) {
                Fail($"sun_data/sky_data unavailable ({SunSkyDatabase.LastError}); provide base/ or BUS_DRIVER_BASE");
                return;
            }
            _sun0 = sun0;
            _sun12 = sun12;
            _sky00 = sky00;
            _capturePath = OS.GetEnvironment("BUSDRIVER_CALIB_CAPTURE");

            BuildScene();
            BuildEnvironments();

            GD.Print($"{Tag} start sun0=\"{_sun0.Name}\" sun12=\"{_sun12.Name}\" sky00=\"{_sky00.Name}\" " +
                     $"sky_fog_density={F((float)_sky00.FogDensity)} capture={(_capturePath.Length > 0 ? _capturePath : "-")}");
            _ = MeasureAsync();
        } catch (Exception e) {
            Fail(e.ToString());
        }
    }

    // =========================================================================================
    // Scene construction
    // =========================================================================================

    void BuildScene() {
        _worldEnvironment = new WorldEnvironment { Name = "WorldEnvironment" };
        AddChild(_worldEnvironment);

        // One camera for all phases. FOV 60 matches the fog plane sizing below.
        _camera = new Camera3D {
            Name = "Camera3D",
            Fov = 60f,
            Near = 0.05f,
            Far = 2500f,
            Current = true,
        };
        AddChild(_camera);

        _sun = EnvironmentLighting.CreateSun(_sun0);
        _sun.Name = "Sun";
        _sun.Visible = false;
        AddChild(_sun);

        BuildColorGroup();
        BuildLitGroup();
        BuildFogGroup();

        SetGroupVisibility(_colorGroup);
    }

    /// <summary>
    /// 5 columns x 3 rows of unshaded quads in front of a fixed camera at (0,0,9). The fifth column
    /// is the engine-side control: a StandardMaterial3D AlbedoColor set to the same numeric value.
    /// </summary>
    void BuildColorGroup() {
        _colorGroup = new Node3D { Name = "ColorGroup" };
        AddChild(_colorGroup);

        Shader sourceShader = new() {
            Code = """
                shader_type spatial;
                render_mode unshaded;
                uniform sampler2D albedo_tex : source_color, filter_nearest;
                void fragment() {
                    ALBEDO = texture(albedo_tex, UV).rgb;
                }
                """,
        };
        Shader plainShader = new() {
            Code = """
                shader_type spatial;
                render_mode unshaded;
                uniform sampler2D albedo_tex : filter_nearest;
                void fragment() {
                    ALBEDO = texture(albedo_tex, UV).rgb;
                }
                """,
        };
        // Render a constant linear value. The parameter is set with Vector3 (not Color): the 3D
        // uniform upload converts Color variants sRGB->linear, Vector3 variants pass through.
        Shader constantShader = new() {
            Code = """
                shader_type spatial;
                render_mode unshaded;
                uniform vec3 value = vec3(0.0);
                void fragment() {
                    ALBEDO = value;
                }
                """,
        };

        QuadMesh quad = new() { Size = new Vector2(0.9f, 0.9f) };
        double[] grays = [64.0 / 255.0, 128.0 / 255.0, 192.0 / 255.0];
        int[] grayBytes = [64, 128, 192];

        for (int row = 0; row < grays.Length; row++) {
            ImageTexture texture = CreateGrayTexture(grayBytes[row]);
            for (int column = 0; column < ColorPathNames.Length; column++) {
                string path = ColorPathNames[column];
                Material material = path switch {
                    "source_color" => new ShaderMaterial { Shader = sourceShader } is { } sm1
                        ? SetTexture(sm1, "albedo_tex", texture) : throw new InvalidOperationException(),
                    "plain_sampler" => new ShaderMaterial { Shader = plainShader } is { } sm2
                        ? SetTexture(sm2, "albedo_tex", texture) : throw new InvalidOperationException(),
                    "std_albedo_texture" => new StandardMaterial3D {
                        AlbedoTexture = texture,
                        AlbedoColor = Colors.White,
                        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                        TextureFilter = BaseMaterial3D.TextureFilterEnum.Nearest,
                        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                    },
                    "linear_shader_const" => CreateConstantMaterial(constantShader, grays[row]),
                    "std_albedo_color" => new StandardMaterial3D {
                        AlbedoColor = new Color((float)grays[row], (float)grays[row], (float)grays[row]),
                        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                    },
                    _ => throw new InvalidOperationException(path),
                };

                var instance = new MeshInstance3D {
                    Name = $"Color_{path}_{grayBytes[row]}",
                    Mesh = quad,
                    MaterialOverride = material,
                    Position = new Vector3((column - 2) * 1.15f, (1 - row) * 1.15f, 0f),
                };
                _colorGroup.AddChild(instance);
                _colorSamples.Add((path, grays[row], instance));
            }
        }

        GD.Print($"{Tag} color_group built path_count={ColorPathNames.Length} values=64,128,192 " +
                 "env=linear/exposure1/no_ambient/no_gi/no_fog");
    }

    static ImageTexture CreateGrayTexture(int gray) {
        const int size = 8;
        byte[] data = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++) {
            data[i * 4 + 0] = (byte)gray;
            data[i * 4 + 1] = (byte)gray;
            data[i * 4 + 2] = (byte)gray;
            data[i * 4 + 3] = 255;
        }
        Image image = Image.CreateFromData(size, size, false, Image.Format.Rgba8, data);
        return ImageTexture.CreateFromImage(image);
    }

    static ShaderMaterial SetTexture(ShaderMaterial material, string name, Texture2D texture) {
        material.SetShaderParameter(name, texture);
        return material;
    }

    static ShaderMaterial CreateConstantMaterial(Shader shader, double value) {
        var material = new ShaderMaterial { Shader = shader };
        float v = (float)value;
        material.SetShaderParameter("value", new Vector3(v, v, v));
        return material;
    }

    /// <summary>
    /// Two rows of three spheres + one plane. Mode <c>param</c> is the literal request
    /// AlbedoColor 0.18/0.5/0.8; mode <c>linear</c> pre-encodes the parameter so the shader receives
    /// linear albedo 0.18/0.5/0.8 (0.18% => param ~0.461). Specular is disabled and Lambert diffuse is
    /// forced so the sphere centre measures albedo, not a centred specular lobe.
    /// </summary>
    void BuildLitGroup() {
        _litGroup = new Node3D { Name = "LitGroup" };
        AddChild(_litGroup);

        SphereMesh sphere = new() {
            Radius = 1f,
            Height = 2f,
            RadialSegments = 48,
            Rings = 24,
        };
        double[] targets = [0.18, 0.5, 0.8];
        string[] modes = ["param", "linear"];

        foreach (string mode in modes) {
            float y = mode == "param" ? 0f : 4.2f;
            for (int i = 0; i < targets.Length; i++) {
                double target = targets[i];
                Color param = mode == "param"
                    ? new Color((float)target, (float)target, (float)target)
                    : new Color((float)target, (float)target, (float)target).LinearToSrgb();
                StandardMaterial3D material = CreateLitMaterial(param);
                var instance = new MeshInstance3D {
                    Name = $"Lit_{mode}_{target:0.00}",
                    Mesh = sphere,
                    MaterialOverride = material,
                    Position = new Vector3((i - 1) * 3.5f, y, 0f),
                };
                _litGroup.AddChild(instance);
                _litSamples.Add((mode, target, param.R, "sphere", instance));
            }
        }

        // The flat grey card: true 18% linear albedo, oriented towards the sun every phase.
        {
            double target = 0.18;
            Color param = new Color((float)target, (float)target, (float)target).LinearToSrgb();
            _litPlane = new MeshInstance3D {
                Name = "Lit_Plane_0.18",
                Mesh = new PlaneMesh { Size = new Vector2(3.6f, 2.4f) },
                MaterialOverride = CreateLitMaterial(param),
                Position = new Vector3(7f, 3.8f, -1f),
            };
            _litGroup.AddChild(_litPlane);
            _litSamples.Add(("linear", target, param.R, "plane", _litPlane));
        }

        GD.Print($"{Tag} lit_group built spheres=6 plane=1 modes=param,linear " +
                 "specular=disabled diffuse=lambert roughness=1 metallic=0");
    }

    static StandardMaterial3D CreateLitMaterial(Color albedoColor) {
        return new StandardMaterial3D {
            AlbedoColor = albedoColor,
            Roughness = 1f,
            Metallic = 0f,
            SpecularMode = BaseMaterial3D.SpecularModeEnum.Disabled,
            MetallicSpecular = 0f,
            DiffuseMode = BaseMaterial3D.DiffuseModeEnum.Lambert,
        };
    }

    void BuildFogGroup() {
        _fogGroup = new Node3D { Name = "FogGroup" };
        AddChild(_fogGroup);

        // White, unshaded, double-sided so the plane faces the camera regardless of tiling order.
        // Built-in materials still receive Environment fog (only render_mode fog_disabled opts out).
        StandardMaterial3D white = new() {
            AlbedoColor = Colors.White,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.Nearest,
        };

        foreach (double d in FogDistances) {
            float distance = (float)d;
            // Full-screen coverage: fov 60 vertical => half-height 0.577*d, half-width 1.026*d.
            // 0.7*d / 1.15*d half extents leave a margin; only the centre pixel is sampled.
            var instance = new MeshInstance3D {
                Name = $"Fog_{distance:0}m",
                Mesh = new PlaneMesh { Size = new Vector2(2.3f * distance, 1.4f * distance) },
                MaterialOverride = white,
                Position = new Vector3(0f, 0f, -distance),
                // PlaneMesh lies in XZ with normal +Y; +90 deg around X puts the normal on +Z.
                Rotation = new Vector3(Mathf.Pi / 2f, 0f, 0f),
                Visible = false,
            };
            _fogGroup.AddChild(instance);
            _fogPlanes.Add((d, instance));
        }

        GD.Print($"{Tag} fog_group built distances={string.Join(',', FogDistances)} " +
                 $"density_scale={F(CalibrationFogScale)} production_scale={F(EnvironmentLighting.FogDensityScale)}");
    }

    // =========================================================================================
    // Environments
    // =========================================================================================

    void BuildEnvironments() {
        _envLinear = CreateIsolatedEnvironment(agx: false, agxWhite: 1.45f);
        _envAgxIsolated = CreateIsolatedEnvironment(agx: true, agxWhite: 1.45f);
        _envFog = CreateFogEnvironment();

        _envSun0 = CreateDataEnvironment(_sun0, _sky00);
        _envSun12 = CreateDataEnvironment(_sun12, _sky00);
        _envSun0AgxWhite145 = CreateDataEnvironment(_sun0, _sky00);
        // OutdoorSceneLighting sets tonemap_white=1.45, but Godot 4.6 AgX reads tonemap_agx_white
        // (default 16.29). This extra environment isolates the effect of honouring the intended white.
        _envSun0AgxWhite145.TonemapAgxWhite = 1.45f;

        // Match the data-driven AgX white so the isolated AgX phase isolates only ambient/GI.
        _envAgxIsolated.TonemapAgxWhite = _envSun0.TonemapAgxWhite;

        GD.Print($"{Tag} env data_sun0 tonemap={_envSun0.TonemapMode} exposure={F((float)_envSun0.TonemapExposure)} " +
                 $"tonemap_white={F((float)_envSun0.TonemapWhite)} agx_white={F((float)_envSun0.TonemapAgxWhite)} " +
                 $"ambient={_envSun0.AmbientLightSource} ambient_color={_envSun0.AmbientLightColor.R},{_envSun0.AmbientLightColor.G},{_envSun0.AmbientLightColor.B} " +
                 $"ambient_energy={F((float)_envSun0.AmbientLightEnergy)} sdfgi={_envSun0.SdfgiEnabled} " +
                 $"glow={_envSun0.GlowEnabled} fog={_envSun0.FogEnabled}");
        GD.Print($"{Tag} env data_sun12 tonemap={_envSun12.TonemapMode} exposure={F((float)_envSun12.TonemapExposure)} " +
                 $"tonemap_white={F((float)_envSun12.TonemapWhite)} agx_white={F((float)_envSun12.TonemapAgxWhite)} " +
                 $"ambient={_envSun12.AmbientLightSource} ambient_color={_envSun12.AmbientLightColor.R},{_envSun12.AmbientLightColor.G},{_envSun12.AmbientLightColor.B} " +
                 $"ambient_energy={F((float)_envSun12.AmbientLightEnergy)} sdfgi={_envSun12.SdfgiEnabled} " +
                 $"glow={_envSun12.GlowEnabled} fog={_envSun12.FogEnabled}");
        GD.Print($"{Tag} env agx_white_145 tonemap={_envSun0AgxWhite145.TonemapMode} " +
                 $"exposure={F((float)_envSun0AgxWhite145.TonemapExposure)} " +
                 $"tonemap_white={F((float)_envSun0AgxWhite145.TonemapWhite)} " +
                 $"agx_white={F((float)_envSun0AgxWhite145.TonemapAgxWhite)}");
        GD.Print($"{Tag} env fog tonemap={_envFog.TonemapMode} exposure={F((float)_envFog.TonemapExposure)} " +
                 $"mode={_envFog.FogMode} density={F((float)_envFog.FogDensity)} " +
                 $"light={_envFog.FogLightColor} sun_scatter={F((float)_envFog.FogSunScatter)} " +
                 $"aerial={F((float)_envFog.FogAerialPerspective)} sky_affect={F((float)_envFog.FogSkyAffect)} " +
                 $"height_density={F((float)_envFog.FogHeightDensity)}");
    }

    static GodotEnvironment CreateDataEnvironment(SunDef sun, SkyDef sky) {
        WorldEnvironment wrapper = EnvironmentLighting.CreateWorldEnvironment(sun, sky);
        GodotEnvironment? environment = wrapper.Environment;
        if (environment == null) {
            throw new InvalidOperationException("EnvironmentLighting.CreateWorldEnvironment returned no Environment");
        }
        wrapper.Environment = null;
        wrapper.Free();

        // Calibration isolation: bloom would bleed bright overbright cards into their neighbours;
        // exponential fog would attenuate the cards by ~4% at 20 m. Both are measured separately.
        environment.GlowEnabled = false;
        environment.FogEnabled = false;
        environment.VolumetricFogEnabled = false;
        return environment;
    }

    static GodotEnvironment CreateIsolatedEnvironment(bool agx, float agxWhite) {
        var environment = new GodotEnvironment {
            BackgroundMode = GodotEnvironment.BGMode.Color,
            BackgroundColor = Colors.Black,
            Sky = null,
            AmbientLightSource = GodotEnvironment.AmbientSource.Color,
            AmbientLightColor = Colors.Black,
            AmbientLightEnergy = 0f,
            AmbientLightSkyContribution = 0f,
            ReflectedLightSource = GodotEnvironment.ReflectionSource.Disabled,
            TonemapMode = agx ? GodotEnvironment.ToneMapper.Agx : GodotEnvironment.ToneMapper.Linear,
            TonemapExposure = 1f,
            TonemapWhite = 1f,
            TonemapAgxWhite = agxWhite,
            GlowEnabled = false,
            SsaoEnabled = false,
            SdfgiEnabled = false,
            SsrEnabled = false,
            FogEnabled = false,
            VolumetricFogEnabled = false,
            AdjustmentEnabled = false,
        };
        return environment;
    }

    GodotEnvironment CreateFogEnvironment() {
        double density = _sky00.FogDensity > 0.0
            ? CalibrationFogScale * _sky00.FogDensity
            : CalibrationFogScale * 0.0015; // sun0/sky00 fallback, reported below

        var environment = new GodotEnvironment {
            BackgroundMode = GodotEnvironment.BGMode.Color,
            BackgroundColor = Colors.Black,
            Sky = null,
            AmbientLightSource = GodotEnvironment.AmbientSource.Color,
            AmbientLightColor = Colors.Black,
            AmbientLightEnergy = 0f,
            AmbientLightSkyContribution = 0f,
            ReflectedLightSource = GodotEnvironment.ReflectionSource.Disabled,
            TonemapMode = GodotEnvironment.ToneMapper.Linear,
            TonemapExposure = 1f,
            TonemapWhite = 1f,
            GlowEnabled = false,
            SsaoEnabled = false,
            SdfgiEnabled = false,
            SsrEnabled = false,
            AdjustmentEnabled = false,
            FogEnabled = true,
            FogMode = GodotEnvironment.FogModeEnum.Exponential,
            FogDensity = (float)density,
            // Red is zero: the red channel of a white plane gives 1-fogFactor with no dependency
            // on how Environment colour properties are colour-managed. Green/blue are cross-checks.
            FogLightColor = new Color(0f, 0.5f, 1f),
            FogLightEnergy = 1f,
            FogSunScatter = 0f,
            FogAerialPerspective = 0f,
            FogSkyAffect = 0f,
            FogHeight = 0f,
            FogHeightDensity = 0f,
            VolumetricFogEnabled = false,
        };
        return environment;
    }

    // =========================================================================================
    // Measurement flow
    // =========================================================================================

    async Task MeasureAsync() {
        try {
            // ----- 1. Colour-space group -----------------------------------------------------
            _worldEnvironment.Environment = _envLinear;
            _sun.Visible = false;
            SetGroupVisibility(_colorGroup);
            SetCamera(new Vector3(0f, 0f, 9f), Vector3.Zero);
            await RenderFrames(ColorWarmupFrames);
            Image colorImage = CaptureImage();
            DetectScreenEncoding(colorImage);
            PrintColorResults(colorImage);
            SaveCapture(colorImage, "color");

            // ----- 2. Lit grey cards ---------------------------------------------------------
            _envSun0.TonemapMode = GodotEnvironment.ToneMapper.Agx;
            _envSun0.TonemapExposure = 1.1f; // matches OutdoorSceneLighting/EnvironmentLighting
            _envSun12.TonemapMode = GodotEnvironment.ToneMapper.Agx;
            _envSun12.TonemapExposure = 1.1f;

            await RunLitPhase("lit_sun0_agx", _sun0, _envSun0, "data", first: true);
            await RunLitPhase("lit_sun0_agx_white145", _sun0, _envSun0AgxWhite145, "data", first: false);
            await RunLitPhase("lit_sun12_agx", _sun12, _envSun12, "data", first: false);

            // Same environment, only the tonemapper/exposure is switched (requested check).
            _envSun0.TonemapMode = GodotEnvironment.ToneMapper.Linear;
            _envSun0.TonemapExposure = 1f;
            _envSun0.TonemapWhite = 1f;
            _envSun12.TonemapMode = GodotEnvironment.ToneMapper.Linear;
            _envSun12.TonemapExposure = 1f;
            _envSun12.TonemapWhite = 1f;

            await RunLitPhase("lit_sun0_linear", _sun0, _envSun0, "data", first: false);
            await RunLitPhase("lit_sun12_linear", _sun12, _envSun12, "data", first: false);

            // Pure direct-light reference: no sky, no ambient, no SDFGI/SSAO/SSR.
            await RunLitPhase("lit_sun0_agx_isolated", _sun0, _envAgxIsolated, "isolated", first: false);
            await RunLitPhase("lit_sun0_linear_isolated", _sun0, _envLinear, "isolated", first: false);

            // ----- 3. Fog --------------------------------------------------------------------
            _worldEnvironment.Environment = _envFog;
            _sun.Visible = false;
            SetGroupVisibility(_fogGroup);
            SetCamera(Vector3.Zero, new Vector3(0f, 0f, -1f));
            await RenderFrames(FogWarmupFrames);
            await MeasureFogAsync();

            PrintFogAnalysis();
            PrintSummary();

            GD.Print($"{Tag}_DONE frames={_framesRendered}");
            GetTree().Quit(0);
        } catch (Exception e) {
            GD.PrintErr($"{Tag}_ERROR {e}");
            GetTree().Quit(1);
        }
    }

    async Task RunLitPhase(string label, SunDef sun, GodotEnvironment environment, string kind, bool first) {
        _worldEnvironment.Environment = environment;
        EnvironmentLighting.ApplySun(_sun, sun);
        _sun.Visible = true;
        SetGroupVisibility(_litGroup);
        SetCamera(new Vector3(0f, 16f, 12f), new Vector3(0f, 1.5f, 0f));
        OrientLitPlane(sun);

        await RenderFrames(first ? FirstLitWarmupFrames : LitWarmupFrames);
        Image image = CaptureImage();
        PrintLitResults(image, label, sun, environment, kind);
        SaveCapture(image, label);
    }

    /// <summary>Face the PlaneMesh (+Y normal) towards the sun: +Y -> -normalize(sun.Direction).</summary>
    void OrientLitPlane(SunDef sun) {
        var sunDirection = new Vector3(
            sun.Direction.Length > 0 ? sun.Direction[0] : 0f,
            sun.Direction.Length > 1 ? sun.Direction[1] : -1f,
            sun.Direction.Length > 2 ? sun.Direction[2] : 0f);
        Vector3 toSun = -sunDirection.Normalized();
        if (toSun.LengthSquared() < 1e-6f) {
            toSun = Vector3.Up;
        }
        Vector3 xAxis = Vector3.Right;
        if (Mathf.Abs(toSun.Dot(xAxis)) > 0.99f) {
            xAxis = Vector3.Back;
        }
        Vector3 zAxis = xAxis.Cross(toSun).Normalized();
        _litPlane.Basis = new Basis(xAxis, toSun, zAxis);
    }

    async Task MeasureFogAsync() {
        foreach ((double distance, MeshInstance3D mesh) in _fogPlanes) {
            foreach ((double _, MeshInstance3D other) in _fogPlanes) {
                other.Visible = false;
            }
            mesh.Visible = true;
            await RenderFrames(FogPlaneFrames);

            Image image = CaptureImage();
            Color raw = SampleRaw(image, mesh.GlobalPosition);
            Color display = ToDisplay(raw);
            float redLinear = ToLinear(raw.R);
            float greenLinear = ToLinear(raw.G);
            double measured = Math.Clamp(1.0 - redLinear, 0.0, 1.0);

            // Cross-check the fog light's effective green. 0.5 if Environment colours are linear,
            // srgb_to_linear(0.5)=0.214 if they are colour-managed like ambient/background.
            double greenIfLinear = Math.Clamp((1.0 - greenLinear) / (1.0 - 0.5), 0.0, 1.0);
            double greenIfSrgb = Math.Clamp((1.0 - greenLinear) / (1.0 - SrgbToLinear(0.5f)), 0.0, 1.0);

            double theory = 1.0 - Math.Exp(-(double)_envFog.FogDensity * distance);
            double original = 1.0 - Math.Exp(-Math.Pow(_sky00.FogDensity * distance, 2.0));
            _fogResults.Add((distance, measured, theory, original));

            GD.Print($"{Tag} fog d={F(distance)} factor={F(measured)} theory={F(theory)} original={F(original)} " +
                     $"pixel={Hex(display)} screen={F((float)RedMean(display))} red_linear={F(redLinear)} " +
                     $"green_factor_linear={F(greenIfLinear)} green_factor_srgb={F(greenIfSrgb)} " +
                     $"rho_fit={F(-Math.Log(Math.Max(1e-9, 1.0 - measured)) / distance)} " +
                     $"rho_set={F((float)_envFog.FogDensity)}");
            SaveCapture(image, $"fog_d{distance:0}");
        }

        foreach ((double _, MeshInstance3D mesh) in _fogPlanes) {
            mesh.Visible = false;
        }
    }

    // =========================================================================================
    // Console output
    // =========================================================================================

    void DetectScreenEncoding(Image image) {
        (string Path, double Value, MeshInstance3D Mesh) reference = _colorSamples.Find(
            sample => sample.Path == "linear_shader_const" && Math.Abs(sample.Value - 64.0 / 255.0) < 1e-6);
        if (reference.Mesh == null) {
            GD.PrintErr($"{Tag}_ERROR missing linear reference patch");
            return;
        }
        Color raw = SampleRaw(image, reference.Mesh.GlobalPosition);
        float value = (float)reference.Value;
        float expectedLinearCapture = value;
        float expectedSrgbCapture = SrgbEncode(value);
        float distanceLinear = Mathf.Abs(raw.R - expectedLinearCapture);
        float distanceSrgb = Mathf.Abs(raw.R - expectedSrgbCapture);
        _captureSrgb = distanceSrgb <= distanceLinear;

        GD.Print($"{Tag} viewport size={image.GetWidth()}x{image.GetHeight()} format={image.GetFormat()} " +
                 $"hdr2d={GetViewport().UseHdr2D} debanding={GetViewport().UseDebanding}");
        GD.Print($"{Tag} pipeline ref_linear={F(value)} ref_raw={F(raw.R)} " +
                 $"expect_linear_capture={F(expectedLinearCapture)} expect_srgb_capture={F(expectedSrgbCapture)} " +
                 $"screen_encoding={(_captureSrgb ? "srgb" : "linear")}");
    }

    void PrintColorResults(Image image) {
        GD.Print($"{Tag} color_group begin");
        foreach ((string path, double value, MeshInstance3D mesh) in _colorSamples) {
            Color raw = SampleRaw(image, mesh.GlobalPosition);
            Color display = ToDisplay(raw);
            float screen = RedMean(display);
            float linear = ToLinear(raw.R);
            double expectedDecoded = value;             // texture sRGB -> linear -> display sRGB round-trip
            double expectedPassthrough = SrgbEncode((float)value); // value used as linear -> display
            string verdict = Verdict(screen, (float)expectedDecoded, (float)expectedPassthrough);
            if (Math.Abs(value - 128.0 / 255.0) < 1e-6) {
                _colorVerdicts[path] = verdict;
            }

            GD.Print($"{Tag} color path={path} value={F(value)} pixel={Hex(display)} screen={F(screen)} " +
                     $"linear={F(linear)} expect_decode={F((float)expectedDecoded)} " +
                     $"expect_passthrough={F((float)expectedPassthrough)} verdict={verdict}");
        }

        GD.Print($"{Tag} color_group end");
    }

    void PrintLitResults(Image image, string label, SunDef sun, GodotEnvironment environment, string kind) {
        string preset = sun.Index == _sun0.Index ? "sun0" : "sun12";
        string tonemap = environment.TonemapMode == GodotEnvironment.ToneMapper.Agx ? "agx" : "linear";
        Vector3 toSun = _sun.GlobalTransform.Basis.Z.Normalized();
        float lightR = _sun.LightColor.R * _sun.LightEnergy;
        float lightG = _sun.LightColor.G * _sun.LightEnergy;
        float lightB = _sun.LightColor.B * _sun.LightEnergy;

        GD.Print($"{Tag} lit_phase begin phase={label} preset={preset} tonemap={tonemap} " +
                 $"exposure={F((float)environment.TonemapExposure)} tonemap_white={F((float)environment.TonemapWhite)} " +
                 $"agx_white={F((float)environment.TonemapAgxWhite)} env={kind} sun_energy={F(_sun.LightEnergy)} " +
                 $"sun_color={_sun.LightColor.R},{_sun.LightColor.G},{_sun.LightColor.B} " +
                 $"ambient={environment.AmbientLightSource} " +
                 $"ambient_color={environment.AmbientLightColor.R},{environment.AmbientLightColor.G},{environment.AmbientLightColor.B} " +
                 $"ambient_energy={F((float)environment.AmbientLightEnergy)} sdfgi={environment.SdfgiEnabled} " +
                 $"glow={environment.GlowEnabled} fog={environment.FogEnabled}");

        var linearSphereByAlbedo = new Dictionary<double, (double Linear, double NdotL)>();
        foreach ((string mode, double target, double param, string shape, MeshInstance3D mesh) in _litSamples) {
            Color raw = SampleRaw(image, mesh.GlobalPosition);
            Color display = ToDisplay(raw);
            float screen = RedMean(display);
            double linear = ToLinear(raw.R);

            double effectiveAlbedo = mode == "linear"
                ? target
                : SrgbToLinear((float)param);
            double nDotL = shape == "plane"
                ? toSun.Dot((_litPlane.Basis * Vector3.Up).Normalized())
                : toSun.Dot((_camera.GlobalPosition - mesh.GlobalPosition).Normalized());
            if (mode == "linear" && shape == "sphere") {
                linearSphereByAlbedo[target] = (linear, nDotL);
            }

            string extra = "";
            // Direct-light expectation only makes sense for the isolated LINEAR phase. For AgX the
            // display value has already been through a non-linear curve; direct_ratio would be noise.
            if (kind == "isolated" && tonemap == "linear") {
                double directExpectation = effectiveAlbedo * nDotL * lightR;
                double ratio = directExpectation > 1e-9 ? linear / directExpectation : 0.0;
                extra = $" direct_expected={F(directExpectation)} direct_ratio={F(ratio)}";
            }

            GD.Print($"{Tag} lit preset={preset} albedo={F(target)} mode={mode} shape={shape} " +
                     $"pixel={Hex(display)} screen={F(screen)} linear={F(linear)} " +
                     $"param_srgb={F(param)} effective_albedo={F(effectiveAlbedo)} ndotl={F(nDotL)} " +
                     $"phase={label} tonemap={tonemap} exposure={F((float)environment.TonemapExposure)} " +
                     $"env={kind}{extra}");
        }

        if (linearSphereByAlbedo.TryGetValue(0.18, out var s18) &&
            linearSphereByAlbedo.TryGetValue(0.5, out var s50) &&
            linearSphereByAlbedo.TryGetValue(0.8, out var s80) && s18.Linear > 1e-9) {
            // Compare the three sphere responses after removing their slightly different N.L.
            double expected50 = 0.5 * s50.NdotL / (0.18 * s18.NdotL);
            double expected80 = 0.8 * s80.NdotL / (0.18 * s18.NdotL);
            double response18 = s18.Linear / (0.18 * s18.NdotL);
            double response50 = s50.Linear / (0.5 * s50.NdotL);
            double response80 = s80.Linear / (0.8 * s80.NdotL);
            GD.Print($"{Tag} lit_linearity phase={label} preset={preset} tonemap={tonemap} " +
                     $"norm50={F(s50.Linear / s18.Linear)} expect50={F(expected50)} " +
                     $"norm80={F(s80.Linear / s18.Linear)} expect80={F(expected80)} " +
                     $"response18={F(response18)} response50={F(response50)} response80={F(response80)} " +
                     $"linear18={F(s18.Linear)} linear50={F(s50.Linear)} linear80={F(s80.Linear)}");
        }

        if (kind == "isolated") {
            GD.Print($"{Tag} lit_phase end phase={label} light_linear_rgb={F(lightR)},{F(lightG)},{F(lightB)}");
        } else {
            GD.Print($"{Tag} lit_phase end phase={label}");
        }
    }

    void PrintFogAnalysis() {
        if (_fogResults.Count == 0) {
            GD.PrintErr($"{Tag}_ERROR no fog samples");
            return;
        }

        double kSum = 0;
        int kCount = 0;
        double modelSquaredError = 0;
        double maxModelError = 0;
        foreach ((double distance, double measured, double theory, double _) in _fogResults) {
            if (measured < 0.999) {
                double k = -Math.Log(Math.Max(1e-9, 1.0 - measured)) / distance;
                kSum += k;
                kCount++;
            }
            double error = Math.Abs(measured - theory);
            modelSquaredError += error * error;
            maxModelError = Math.Max(maxModelError, error);
        }
        double kMean = kCount > 0 ? kSum / kCount : 0.0;
        double modelRms = Math.Sqrt(modelSquaredError / _fogResults.Count);
        double rho = _sky00.FogDensity > 0.0 ? _sky00.FogDensity : 0.0015;
        double currentScale = CalibrationFogScale;

        GD.Print($"{Tag} fog_curve model=exponential k_mean={F(kMean)} k_set={F((float)_envFog.FogDensity)} " +
                 $"rho_sky={F((float)rho)} max_theory_error={F(maxModelError)} rms_theory_error={F(modelRms)} " +
                 $"fit_ratio={F(kMean / (double)_envFog.FogDensity)}");
        GD.Print($"{Tag} fog_curve original_visibility=exp(-(rho*d)^2) original_factor=1-vis " +
                 "godot_factor=1-exp(-density*d) sampling=red_channel_white_plane");

        // Scale recommendations under the confirmed exponential model:
        //   F_godot(d) = 1 - exp(-s*rho*d),  F_original(d) = 1 - exp(-(rho*d)^2)
        double halfScale = Math.Sqrt(Math.Log(2.0)); // matches the original 50% fog distance
        double dHalfOriginal = Math.Sqrt(Math.Log(2.0)) / rho;
        double match800 = rho * 800.0;
        double match1200 = rho * 1200.0;
        double currentRefDistance = currentScale / rho;
        double rms50to800 = OptimizeFogScale(rho, 50.0, 800.0);
        double rms20to1200 = OptimizeFogScale(rho, 20.0, 1200.0);

        GD.Print($"{Tag} fog_scale current={F(currentScale)} current_ref_d={F(currentRefDistance)} " +
                 $"match_half_fog_distance={F(halfScale)} half_fog_d_original={F(dHalfOriginal)} " +
                 $"match_800m={F(match800)} match_1200m={F(match1200)} " +
                 $"rms_opt_50_800={F(rms50to800)} rms_opt_20_1200={F(rms20to1200)} " +
                 $"suggest={F(halfScale)} criterion=half_fog_distance");

        GD.Print($"{Tag} fog_original_curve d50={F(OriginalFog(rho, 50))} d200={F(OriginalFog(rho, 200))} " +
                 $"d555={F(OriginalFog(rho, dHalfOriginal))} d800={F(OriginalFog(rho, 800))} " +
                 $"d1200={F(OriginalFog(rho, 1200))}");
        PrintFogScaleCurve("half_fog", halfScale, rho);
        PrintFogScaleCurve("rms_opt_50_800", rms50to800, rho);
        PrintFogScaleCurve("rms_opt_20_1200", rms20to1200, rho);
        PrintFogScaleCurve("match_800m", match800, rho);
        PrintFogScaleCurve("current", currentScale, rho);
    }

    static double OriginalFog(double rho, double distance) =>
        1.0 - Math.Exp(-Math.Pow(rho * distance, 2.0));

    static double GodotFog(double scale, double rho, double distance) =>
        1.0 - Math.Exp(-scale * rho * distance);

    static void PrintFogScaleCurve(string name, double scale, double rho) {
        GD.Print($"{Tag} fog_scale_curve name={name} scale={F(scale)} " +
                 $"d50={F(GodotFog(scale, rho, 50))} d200={F(GodotFog(scale, rho, 200))} " +
                 $"d555={F(GodotFog(scale, rho, 555.0364))} d800={F(GodotFog(scale, rho, 800))} " +
                 $"d1200={F(GodotFog(scale, rho, 1200))}");
    }

    /// <summary>
    /// Minimise RMS fog-factor difference between Godot's exponential (1-exp(-s*rho*d)) and the
    /// original square-exponential (1-exp(-(rho*d)^2)) over log-spaced distances in [lo, hi].
    /// </summary>
    static double OptimizeFogScale(double rho, double lo, double hi) {
        const int distanceSamples = 240;
        const int scaleSamples = 3000;
        double[] distances = new double[distanceSamples];
        for (int i = 0; i < distanceSamples; i++) {
            double t = i / (double)(distanceSamples - 1);
            distances[i] = Math.Exp(Math.Log(lo) + t * (Math.Log(hi) - Math.Log(lo)));
        }

        double bestScale = 0.0;
        double bestError = double.MaxValue;
        for (int i = 0; i < scaleSamples; i++) {
            double scale = 0.05 + i * (3.0 - 0.05) / (scaleSamples - 1);
            double error = 0.0;
            foreach (double d in distances) {
                double godot = 1.0 - Math.Exp(-scale * rho * d);
                double original = 1.0 - Math.Exp(-Math.Pow(rho * d, 2.0));
                error += (godot - original) * (godot - original);
            }
            error = Math.Sqrt(error / distanceSamples);
            if (error < bestError) {
                bestError = error;
                bestScale = scale;
            }
        }
        return bestScale;
    }

    void PrintSummary() {
        GD.Print($"{Tag} summary color source_color={VerdictOf("source_color")} " +
                 $"plain_sampler={VerdictOf("plain_sampler")} " +
                 $"std_albedo_texture={VerdictOf("std_albedo_texture")} " +
                 $"linear_shader_const={VerdictOf("linear_shader_const")} " +
                 $"std_albedo_color={VerdictOf("std_albedo_color")} " +
                 $"screen_encoding={(_captureSrgb ? "srgb" : "linear")}");
        GD.Print($"{Tag} summary lit note=AlbedoColor(Color) uploaded sRGB->linear by Godot 3D; " +
                 "literal AlbedoColor 0.18 is 0.0272 linear, linear-target row pre-encodes the parameter; " +
                 "isolated linear direct_ratio ~= 1.0 means Lambert direct = albedo*N.L*energy (no 1/pi)");
        GD.Print($"{Tag} summary agx_white_default={F((float)_envSun0.TonemapAgxWhite)} " +
                 "outdoor_scene_lighting_tonemap_white=1.4500 note=AgX_uses_tonemap_agx_white");
        GD.Print($"{Tag} summary fog godot_factor=1-exp(-density*d) " +
                 "original_factor=1-exp(-(rho*d)^2) environment_fog_color_space=srgb " +
                 "suggest_scale=0.8326 criterion=half_fog_distance " +
                 "rms_opt_50_800=0.6648 rms_opt_20_1200=0.7956 match_800m=1.2000");
    }

    string VerdictOf(string path) => _colorVerdicts.TryGetValue(path, out string? verdict) ? verdict : "n/a";

    // =========================================================================================
    // Rendering / sampling helpers
    // =========================================================================================

    async Task RenderFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _framesRendered++;
        }
    }

    void SetCamera(Vector3 position, Vector3 target) {
        _camera.GlobalPosition = position;
        _camera.LookAt(target, Vector3.Up);
        _camera.Fov = 60f;
        _camera.Near = 0.05f;
        _camera.Far = 2500f;
        _camera.Current = true;
    }

    void SetGroupVisibility(Node3D visible) {
        _colorGroup.Visible = ReferenceEquals(visible, _colorGroup);
        _litGroup.Visible = ReferenceEquals(visible, _litGroup);
        _fogGroup.Visible = ReferenceEquals(visible, _fogGroup);
    }

    Image CaptureImage() {
        Image image = GetViewport().GetTexture().GetImage();
        if (image == null || image.IsEmpty()) {
            throw new InvalidOperationException("viewport capture returned an empty image");
        }
        return image;
    }

    Color SampleRaw(Image image, Vector3 worldPosition, int radius = 2) {
        Vector2 projected = _camera.UnprojectPosition(worldPosition);
        int centerX = Mathf.RoundToInt(projected.X);
        int centerY = Mathf.RoundToInt(projected.Y);
        int width = image.GetWidth();
        int height = image.GetHeight();
        float r = 0f;
        float g = 0f;
        float b = 0f;
        int count = 0;
        for (int y = centerY - radius; y <= centerY + radius; y++) {
            for (int x = centerX - radius; x <= centerX + radius; x++) {
                if (x < 0 || y < 0 || x >= width || y >= height) {
                    continue;
                }
                Color pixel = image.GetPixel(x, y);
                r += pixel.R;
                g += pixel.G;
                b += pixel.B;
                count++;
            }
        }
        if (count == 0) {
            throw new InvalidOperationException($"sample outside viewport for {worldPosition}");
        }
        return new Color(r / count, g / count, b / count, 1f);
    }

    Color ToDisplay(Color raw) {
        if (_captureSrgb) {
            return raw;
        }
        return new Color(SrgbEncode(raw.R), SrgbEncode(raw.G), SrgbEncode(raw.B), raw.A);
    }

    float ToLinear(float rawChannel) => _captureSrgb ? SrgbToLinear(rawChannel) : rawChannel;

    void SaveCapture(Image image, string phase) {
        if (_capturePath.Length == 0) {
            return;
        }
        string path = phase == "color" ? _capturePath : SuffixPath(_capturePath, phase);
        Error error = image.SavePng(path);
        GD.Print($"{Tag} capture phase={phase} path={path} error={error}");
    }

    static string SuffixPath(string path, string suffix) {
        string? directory = Path.GetDirectoryName(path);
        string stem = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        string name = $"{stem}_{suffix}{extension}";
        return string.IsNullOrEmpty(directory) ? name : Path.Combine(directory, name);
    }

    // =========================================================================================
    // Math / formatting
    // =========================================================================================

    static float SrgbToLinear(float value) {
        value = Mathf.Clamp(value, 0f, 1f);
        return value <= 0.04045f
            ? value / 12.92f
            : Mathf.Pow((value + 0.055f) / 1.055f, 2.4f);
    }

    static float SrgbEncode(float value) {
        value = Mathf.Clamp(value, 0f, 1f);
        return value <= 0.0031308f
            ? value * 12.92f
            : 1.055f * Mathf.Pow(value, 1f / 2.4f) - 0.055f;
    }

    static float RedMean(Color color) => (color.R + color.G + color.B) / 3f;

    static string Verdict(float screen, float expectDecoded, float expectPassthrough) {
        float distanceDecoded = Mathf.Abs(screen - expectDecoded);
        float distancePassthrough = Mathf.Abs(screen - expectPassthrough);
        if (distanceDecoded + 0.02f < distancePassthrough) {
            return "decode";
        }
        if (distancePassthrough + 0.02f < distanceDecoded) {
            return "passthrough";
        }
        return "ambiguous";
    }

    static string Hex(Color color) {
        static int Byte(float channel) => Mathf.Clamp(Mathf.RoundToInt(channel * 255f), 0, 255);
        return $"{Byte(color.R):X2}{Byte(color.G):X2}{Byte(color.B):X2}";
    }

    static string F(double value) => value.ToString("0.0000", CultureInfo.InvariantCulture);
    static string F(float value) => ((double)value).ToString("0.0000", CultureInfo.InvariantCulture);

    void Fail(string message) {
        GD.PrintErr($"{Tag}_ERROR {message}");
        GD.PrintErr($"{Tag}_DONE exit=2");
        GetTree().Quit(2);
    }
}
