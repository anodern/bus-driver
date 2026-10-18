using System;
using System.Collections.Generic;
using BusDriver.Core.fs;
using BusDriver.World;
using Godot;

namespace BusDriver;

/// <summary>
/// Dev scene that renders one row of representative P0 materials (one per effect family) so the
/// material converter and the family gdshaders can be validated visually and via console errors.
///
/// <para>Run without <c>--headless</c>: <c>godot --path . scenes/dev/MaterialProbe.tscn</c>.
/// Set <c>BUSDRIVER_PROBE_CAPTURE=&lt;png&gt;</c> to save a frame and quit.
/// Set <c>BUSDRIVER_PROBE_LEGACY_ENV=1</c> to enable the original additive cubemap reflection term.</para>
/// </summary>
public partial class MaterialProbeScene : Node3D {
    /// <summary>"Family|material path" entries, all with textures present in the shipped base copy.</summary>
    static readonly string[] Candidates = [
        "Surface|/material/road/asphalt.mat",
        "Surface|/material/terrain/grass_green.mat",
        "Surface|/vehicle/driveable/opalin/opalin_white.dif_spec.mat",
        "SurfaceDiffuse|/vehicle/driveable/shutong/back.dif.mat",
        "SurfaceDiffuse|/vehicle/driveable/bydbus/crowd1.dif.mat",
        "SurfaceCutout|/model/vegetation/spruce.mat",
        "SurfaceCutout|/model/misc/bridges/pittsburgh.dif.mat",
        "DecalOver|/material/road/lines.mat",
        "DecalOver|/material/road/cracks.mat",
        "SurfaceEnv|/vehicle/driveable/bydbus/body.dif_spec.add.env.mat",
        "SurfaceEnv|/vehicle/driveable/bydbus/blue.dif_spec.add.env.mat",
        "SurfaceEnv|/vehicle/driveable/bydbus/logo.dif_spec.add.env.mat",
        "Emissive|/vehicle/driveable/bydbus/remark.dif_lum.mat",
        "Emissive|/vehicle/driveable/bydbus/number.dif_lum.mat",
        "UnlitSign|/automat/07/07736e.mat",
        "UnlitSign|/automat/0d/37281a.mat",
        "UnlitAdd|/material/decal/lamp1.mat",
        "UnlitAdd|/material/decal/ai_light.mat",
        "UnlitShadowSub|/material/decal/traffic_shadow.mat",
        "Glass|/vehicle/driveable/bydbus/gl01.none_spec.add.env.tintadd.mat",
        "Water|/material/terrain/water/water_ocean.mat",
        "Water|/material/terrain/water/water_river.mat",
        // ---- P1 batch ----
        "Weight2|/automat/00/51f65c.mat",
        "Weight2|/automat/06/5d750c.mat",
        "AlphaSmooth|/automat/12/076da7.mat",
        "AlphaSmooth|/automat/14/fe5ea8.mat",
        "Projection|/material/decal/beam_hi.mat",
        "Projection|/material/decal/beam_lo.mat",
        "UnlitLight|/automat/57/b2975d.mat",
        "Opac|/automat/1f/765011.mat",
    ];

    Label? _hud;
    readonly List<string> _lines = [];
    int _fallbacks;

    public override void _Ready() {
        if (OS.GetEnvironment("BUSDRIVER_PROBE_LEGACY_ENV") == "1") {
            GraphicsSettings.StyleLegacyEnv = true;
        }

        // Sun/sky defaults from the shipped tables; fall back to the built-in defaults if VFS is absent.
        if (SunSkyDatabase.TryGetSun(0, out SunDef sun) && SunSkyDatabase.TryGetSky(0, out SkyDef sky)) {
            MaterialGlobals.SetSunSky(sun, sky);
            MaterialGlobals.NightBlend = sun.Night ? 1f : 0f;
        }
        AddChild(OutdoorSceneLighting.CreateSun());
        AddChild(OutdoorSceneLighting.CreateWorldEnvironment());

        var camera = new Camera3D {
            Name = "Camera3D",
            Position = new Vector3(0f, 1.4f, 16.5f),
            Fov = 60f,
            Current = true,
        };
        AddChild(camera);
        camera.LookAt(new Vector3(0f, -0.6f, 0f), Vector3.Up);

        var ground = new MeshInstance3D {
            Name = "Ground",
            Mesh = new PlaneMesh { Size = new Vector2(48f, 28f) },
            Position = new Vector3(0f, -5.1f, 0f),
            MaterialOverride = new StandardMaterial3D {
                AlbedoColor = new Color(0.16f, 0.16f, 0.18f),
                Roughness = 0.9f,
            },
        };
        AddChild(ground);

        int index = 0;
        foreach (string candidate in Candidates) {
            int separator = candidate.IndexOf('|');
            if (separator <= 0) {
                continue;
            }
            string family = candidate[..separator];
            string matPath = candidate[(separator + 1)..];
            int column = index % 6;
            int row = index / 6;
            var position = new Vector3((column - 2.5f) * 2.25f, 3.4f - row * 1.8f, 0f);
            index++;
            AddProbeItem(family, matPath, position);
        }

        _hud = new Label {
            Name = "Hud",
            OffsetLeft = 12f,
            OffsetTop = 10f,
        };
        AddChild(_hud);

        GD.Print($"MaterialProbe: {index} items, legacy_env={GraphicsSettings.StyleLegacyEnv}");
        string capturePath = OS.GetEnvironment("BUSDRIVER_PROBE_CAPTURE");
        if (!string.IsNullOrEmpty(capturePath)) {
            _ = CaptureAndQuit(capturePath);
        }
    }

    void AddProbeItem(string family, string matPath, Vector3 position) {
        var root = new Node3D { Name = $"Probe_{family}_{_lines.Count}", Position = position };
        AddChild(root);

        Material? material = null;
        string shaderInfo = "fallback";
        try {
            MatFile mat = Cache.LoadMat(matPath);
            material = MatMaterialFactory.Create(mat);
            if (material is ShaderMaterial { Shader: not null } shaderMaterial) {
                shaderInfo = shaderMaterial.Shader.ResourcePath;
                if (shaderMaterial.NextPass is ShaderMaterial { Shader: not null } nextPass) {
                    shaderInfo += " + " + nextPass.Shader.ResourcePath[(nextPass.Shader.ResourcePath.LastIndexOf('/') + 1)..];
                }
            } else {
                _fallbacks++;
            }
        } catch (Exception e) {
            _fallbacks++;
            GD.PushWarning($"MaterialProbe: {matPath} failed: {e.Message}");
        }

        bool flat = family is "DecalOver" or "UnlitSign" or "UnlitAdd" or "UnlitShadowSub";
        MeshInstance3D instance = flat
            ? new MeshInstance3D { Mesh = new QuadMesh { Size = new Vector2(1.55f, 1.55f) } }
            : new MeshInstance3D { Mesh = new SphereMesh { Radius = 0.62f, Height = 1.24f, RadialSegments = 32, Rings = 16 } };
        instance.Position = new Vector3(0f, flat ? 0.25f : 0f, 0f);

        if (material != null) {
            instance.MaterialOverride = material;
        }
        root.AddChild(instance);

        var label = new Label3D {
            Text = $"{family}\n{matPath[(matPath.LastIndexOf('/') + 1)..]}",
            FontSize = 40,
            PixelSize = 0.0042f,
            Position = new Vector3(0f, flat ? 1.15f : 0.95f, 0f),
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            Modulate = new Color(1f, 1f, 1f),
            OutlineSize = 6,
        };
        root.AddChild(label);

        _lines.Add($"{family,-16} {matPath}  -> {shaderInfo}");
        GD.Print($"PROBE {family,-16} {matPath}  -> {shaderInfo}");
    }

    public override void _Process(double delta) {
        if (_hud == null) {
            return;
        }
        _hud.Text = $"MaterialProbe: {Candidates.Length} materials, {_fallbacks} fallbacks\n" +
            "BUSDRIVER_PROBE_CAPTURE=<png> to capture; BUSDRIVER_PROBE_LEGACY_ENV=1 for legacy cubemap";
    }

    async System.Threading.Tasks.Task CaptureAndQuit(string capturePath) {
        for (int i = 0; i < 150; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(capturePath);
        GD.Print($"PROBE_CAPTURE path={capturePath} error={error} size={image.GetWidth()}x{image.GetHeight()}");
        GD.Print($"PROBE_FALLBACKS {_fallbacks}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }
}
