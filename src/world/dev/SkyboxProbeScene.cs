using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World.Dev;

/// <summary>
/// 独立验证场景（不依赖 EnvironmentLighting 的正式集成点）：自己搭灯光、环境、地面、
/// 一排盒子、水面反射测试对象和相机，用于对比三档天空模式
/// （<c>godot</c> / <c>original</c> / <c>hybrid</c>）的原版贴图投影、顶盖、太阳盘与
/// PhysicalSky 环境光/反射。
///
/// <para><b>环境变量</b></para>
/// <list type="bullet">
///   <item><c>BUSDRIVER_SKY_MODE=godot|original|hybrid</c>（默认 hybrid，由 SkyboxController 解析）</item>
///   <item><c>BUSDRIVER_SKY_PRESET=0..13</c> / <c>BUSDRIVER_SUN_PRESET=0..36</c>
///     （只给 sky 时按同号 sun 取名，如 sky08→sun8、sky06→sun6）</item>
///   <item><c>BUSDRIVER_SKY_CAPTURE=&lt;png&gt;</c>：非 headless，第 N 帧存图并退出；
///     未显式指定 preset 时依次截 sky00+sun0、sky08+sun8、sky06+sun6 三张</item>
///   <item><c>BUSDRIVER_SKY_CAPTURE_FRAMES=&lt;n&gt;</c>：默认 120</item>
/// </list>
/// </summary>
public partial class SkyboxProbeScene : Node3D {
    readonly List<Preset> _presets = [];
    int _presetIndex;
    string _capturePath = "";
    string _captureRoot = "";
    int _captureFrames = 120;
    Label _hud = null!;
    DirectionalLight3D? _sunLight;
    WorldEnvironment? _worldEnvironment;
    bool _runningCapture;

    readonly record struct Preset(int Sky, int Sun, string CapturePath);

    public override void _Ready() {
        BuildStaticWorld();
        ParsePresets();

        if (_presets.Count == 0) {
            GD.Print("SKY_WARN no preset resolved; nothing to render");
            GetTree().Quit(1);
            return;
        }

        if (_capturePath.Length > 0) {
            if (DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase)) {
                GD.Print("SKY_WARN capture requested in headless mode; no rendering output, aborting");
                GetTree().Quit(1);
                return;
            }
            _ = RunCaptureSequenceAsync();
        } else {
            ApplyPreset(0);
        }
    }

    // ------------------------------------------------------------------------------------------
    // 场景
    // ------------------------------------------------------------------------------------------

    void BuildStaticWorld() {
        var camera = new Camera3D {
            Name = "ProbeCamera",
            Position = new Vector3(0f, 8f, -32f),
            Fov = 60f,
            Near = 0.1f,
            Far = 8000f,
            Current = true,
        };
        AddChild(camera);
        camera.LookAt(new Vector3(0f, 22f, 20f), Vector3.Up);

        // 地面：足够大，地平线落在远裁剪面以内，避免看到地面边缘外的“黑洞”。
        var ground = new MeshInstance3D {
            Name = "Ground",
            Mesh = new PlaneMesh { Size = new Vector2(16000f, 16000f) },
            MaterialOverride = new StandardMaterial3D {
                AlbedoColor = new Color(0.23f, 0.22f, 0.20f),
                Roughness = 0.95f,
                Metallic = 0f,
            },
        };
        AddChild(ground);

        // 水面：低粗糙度金属，靠 Environment.Sky 的反射/IBL 验证 hybrid 的 PhysicalSky 是否生效。
        var water = new MeshInstance3D {
            Name = "ReflectionWater",
            Position = new Vector3(0f, 0.04f, 34f),
            Mesh = new PlaneMesh { Size = new Vector2(120f, 70f) },
            MaterialOverride = new StandardMaterial3D {
                AlbedoColor = new Color(0.015f, 0.025f, 0.035f),
                Metallic = 1f,
                Roughness = 0.035f,
            },
        };
        AddChild(water);

        Color[] colors = [
            new(0.72f, 0.20f, 0.15f),
            new(0.20f, 0.55f, 0.25f),
            new(0.18f, 0.32f, 0.72f),
            new(0.78f, 0.66f, 0.18f),
            new(0.80f, 0.80f, 0.80f),
            new(0.35f, 0.22f, 0.52f),
        ];
        float[] x = [-16f, -9f, -2f, 5f, 12f, 18f];
        float[] z = [-4f, 4f, 12f, 20f, 30f, 42f];
        float[] height = [6f, 9f, 4f, 12f, 7f, 15f];
        for (int i = 0; i < colors.Length; i++) {
            var box = new MeshInstance3D {
                Name = $"ProbeBox{i}",
                Position = new Vector3(x[i], height[i] * 0.5f, z[i]),
                Mesh = new BoxMesh { Size = new Vector3(5f, height[i], 5f) },
                MaterialOverride = new StandardMaterial3D {
                    AlbedoColor = colors[i],
                    Roughness = 0.55f,
                    Metallic = 0f,
                },
            };
            AddChild(box);
        }

        // 一排小柱子：确认穹顶不会盖住近处几何（深度测试）。
        for (int i = 0; i < 5; i++) {
            AddChild(new MeshInstance3D {
                Name = $"ProbePillar{i}",
                Position = new Vector3(-22f + i * 11f, 2f, 58f),
                Mesh = new CylinderMesh {
                    TopRadius = 0.6f,
                    BottomRadius = 0.9f,
                    Height = 4f,
                    RadialSegments = 16,
                },
                MaterialOverride = new StandardMaterial3D {
                    AlbedoColor = new Color(0.55f, 0.52f, 0.45f),
                    Roughness = 0.8f,
                },
            });
        }

        var layer = new CanvasLayer { Name = "ProbeHud" };
        AddChild(layer);
        _hud = new Label {
            Name = "Info",
            Position = new Vector2(24f, 18f),
            Text = "sky probe",
        };
        _hud.AddThemeColorOverride("font_color", Colors.White);
        _hud.AddThemeColorOverride("font_shadow_color", Colors.Black);
        _hud.AddThemeConstantOverride("shadow_offset_x", 2);
        _hud.AddThemeConstantOverride("shadow_offset_y", 2);
        _hud.AddThemeFontSizeOverride("font_size", 22);
        layer.AddChild(_hud);
    }

    // ------------------------------------------------------------------------------------------
    // 预设 / 环境
    // ------------------------------------------------------------------------------------------

    void ParsePresets() {
        _capturePath = System.Environment.GetEnvironmentVariable("BUSDRIVER_SKY_CAPTURE") ?? "";
        _captureFrames = Math.Max(2, EnvInt("BUSDRIVER_SKY_CAPTURE_FRAMES", 120));

        int skyOverride = EnvInt("BUSDRIVER_SKY_PRESET", -1);
        int sunOverride = EnvInt("BUSDRIVER_SUN_PRESET", -1);

        if (_capturePath.Length > 0) {
            _captureRoot = _capturePath;
            if (skyOverride >= 0 || sunOverride >= 0) {
                int sky = skyOverride >= 0 ? skyOverride : 0;
                int sun = sunOverride >= 0 ? sunOverride : DefaultSunForSky(sky);
                _presets.Add(new Preset(sky, sun, ResolveCapturePath(_captureRoot, null, sky, sun)));
            } else {
                (int Sky, int Sun)[] defaults = [(0, 0), (8, 8), (6, 6)];
                foreach ((int sky, int sun) in defaults) {
                    _presets.Add(new Preset(sky, sun, ResolveCapturePath(_captureRoot, "multi", sky, sun)));
                }
            }
        } else {
            int sky = skyOverride >= 0 ? skyOverride : 0;
            int sun = sunOverride >= 0 ? sunOverride : DefaultSunForSky(sky);
            _presets.Add(new Preset(sky, sun, ""));
        }
    }

    static int DefaultSunForSky(int sky) {
        return sky >= 0 && sky < SunSkyDatabase.Suns.Count ? sky : 0;
    }

    void ApplyPreset(int index) {
        _presetIndex = index;
        if (index < 0 || index >= _presets.Count) {
            return;
        }
        Preset preset = _presets[index];

        if (!SunSkyDatabase.TryGetSky(preset.Sky, out SkyDef sky) ||
            !SunSkyDatabase.TryGetSun(preset.Sun, out SunDef sun)) {
            GD.Print($"SKY_WARN preset unavailable sky={preset.Sky} sun={preset.Sun} " +
                     $"skies={SunSkyDatabase.Skies.Count} suns={SunSkyDatabase.Suns.Count}");
            return;
        }

        // 独立验证：不走 EnvironmentLighting.Apply 的集成路径，而是自己创建太阳/环境，
        // 再显式调用 SkyboxController.ApplyToEnvironment（等价于 Lead 的集成点）。
        if (_sunLight == null) {
            _sunLight = EnvironmentLighting.CreateSun(sun);
            AddChild(_sunLight);
        } else {
            EnvironmentLighting.ApplySun(_sunLight, sun);
        }

        if (_worldEnvironment == null) {
            _worldEnvironment = OutdoorSceneLighting.CreateWorldEnvironment();
            AddChild(_worldEnvironment);
        }
        Godot.Environment? environment = _worldEnvironment.Environment;
        if (environment == null) {
            GD.Print("SKY_WARN WorldEnvironment/Environment missing");
            return;
        }

        EnvironmentLighting.ApplyEnvironment(environment, sun, sky);
        ConfigureProbeEnvironment(environment);
        SkyboxController.ApplyToEnvironment(environment, this, sun, sky);

        string mode = SkyboxController.Mode.ToString().ToLowerInvariant();
        bool dome = GetNodeOrNull<Node>(SkyboxController.DomeNodeName) != null ||
                    FindDomeNode(this) != null;
        string material = environment.Sky?.SkyMaterial?.GetType().Name ?? "<null>";
        _hud.Text = $"mode={mode}  sky={preset.Sky:00} \"{sky.Name}\"  sun={preset.Sun} \"{sun.Name}\"\n" +
                    $"sky_material={material}  dome={(dome ? "on" : "off")}  " +
                    $"fog={environment.FogDensity:0.0000}  exposure={environment.TonemapExposure:0.00}";
        GD.Print($"SKY_APPLY mode={mode} sky={preset.Sky} sun={preset.Sun} " +
                 $"sky_name=\"{sky.Name}\" sun_name=\"{sun.Name}\" material={material} dome={dome}");
    }

    void ConfigureProbeEnvironment(Godot.Environment environment) {
        // 独立验证：关掉 SDFGI/SSAO（保留 SSR 与 Glow），AgX + 固定曝光 1.1。
        environment.SdfgiEnabled = false;
        environment.SsaoEnabled = false;
        environment.SsilEnabled = false;
        environment.SsrEnabled = true;
        environment.GlowEnabled = true;
        environment.TonemapMode = Godot.Environment.ToneMapper.Agx;
        environment.TonemapExposure = 1.1f;

        // 这里故意让环境光来自 Environment.Sky：hybrid 时即来自 PhysicalSky，
        // 用于直观验证“原版天空视觉 + Godot 天空光照”同时成立。
        // 正式接入仍由 EnvironmentLighting 决定（当前是 Color ambient）。
        environment.AmbientLightSource = Godot.Environment.AmbientSource.Sky;
        environment.AmbientLightSkyContribution = 1f;
        environment.AmbientLightEnergy = 0.45f;
    }

    static Node? FindDomeNode(Node node) {
        foreach (Node child in node.GetChildren()) {
            if (child is SkyboxController.SkyDome) {
                return child;
            }
            if (FindDomeNode(child) is { } nested) {
                return nested;
            }
        }
        return null;
    }

    // ------------------------------------------------------------------------------------------
    // 截图
    // ------------------------------------------------------------------------------------------

    async Task RunCaptureSequenceAsync() {
        if (_runningCapture) {
            return;
        }
        _runningCapture = true;

        try {
            for (int i = 0; i < _presets.Count; i++) {
                ApplyPreset(i);

                // 等 shader 编译 + 环境贴图/天空 cubemap 更新完成，再截图。
                for (int frame = 0; frame < _captureFrames; frame++) {
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);

                string path = _presets[i].CapturePath;
                if (path.Length == 0) {
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                Image image = GetViewport().GetTexture().GetImage();
                Error error = image.SavePng(path);
                if (error != Error.Ok) {
                    GD.Print($"SKY_WARN capture failed path={path} error={error}");
                    continue;
                }
                GD.Print($"SKY_CAPTURE path={path} mode={SkyboxController.Mode.ToString().ToLowerInvariant()} " +
                         $"sky={_presets[i].Sky} sun={_presets[i].Sun}");
            }
        } catch (Exception e) {
            GD.Print($"SKY_WARN capture sequence failed: {e}");
            GetTree().Quit(1);
            return;
        }

        GetTree().Quit(0);
    }

    static string ResolveCapturePath(string root, string? tag, int sky, int sun) {
        string expanded = root;
        if (!Path.IsPathRooted(expanded)) {
            expanded = Path.Combine(Path.GetTempPath(), expanded);
        }
        if (tag == null) {
            return EnsurePng(expanded);
        }
        string directory = Path.GetDirectoryName(expanded) ?? ".";
        string name = Path.GetFileNameWithoutExtension(expanded);
        return EnsurePng(Path.Combine(directory, $"{name}_sky{sky:00}_sun{sun:00}"));
    }

    static string EnsurePng(string path) {
        return path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? path : path + ".png";
    }

    static int EnvInt(string name, int fallback) {
        string? raw = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value
            : fallback;
    }
}
