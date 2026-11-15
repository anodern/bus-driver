using Godot;

namespace BusDriver.World;

/// <summary>
/// Shared subtropical outdoor lighting tuned for open-world bus scenes:
/// readable direct shadows with enough sky/SDFGI fill to avoid crushed blacks.
/// </summary>
public static class OutdoorSceneLighting {
    public static readonly Vector3 DefaultSunRotationDegrees = new(-55f, -35f, 0f);

    public static DirectionalLight3D CreateSun(Vector3? rotationDegrees = null) {
        var sun = new DirectionalLight3D {
            Name = "Sun",
            RotationDegrees = rotationDegrees ?? DefaultSunRotationDegrees,
            LightColor = new Color(1f, 0.97f, 0.92f),
            LightEnergy = 1.42f,
            LightIndirectEnergy = 1.2f,
            LightAngularDistance = 0.58f,
            ShadowEnabled = true,
            ShadowOpacity = 0.76f,
            ShadowBlur = 1.35f,
            ShadowBias = 0.08f,
            ShadowNormalBias = 1.8f,
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel4Splits,
            DirectionalShadowBlendSplits = true,
            DirectionalShadowMaxDistance = 448f,
            DirectionalShadowFadeStart = 0.68f,
            DirectionalShadowSplit1 = 0.06f,
            DirectionalShadowSplit2 = 0.18f,
            DirectionalShadowSplit3 = 0.42f,
            DirectionalShadowPancakeSize = 12f,
            SkyMode = DirectionalLight3D.SkyModeEnum.LightAndSky,
            LightBakeMode = Light3D.BakeMode.Static,
        };
        return sun;
    }

    public static WorldEnvironment CreateWorldEnvironment() {
        var skyMaterial = new PhysicalSkyMaterial {
            Turbidity = 8f,
            RayleighCoefficient = 2.2f,
            MieCoefficient = 0.006f,
            EnergyMultiplier = 1.2f,
            GroundColor = new Color(0.15f, 0.13f, 0.11f),
        };

        var environment = new Godot.Environment {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky {
                SkyMaterial = skyMaterial,
                RadianceSize = Sky.RadianceSizeEnum.Size256,
            },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = 0.38f,
            AmbientLightSkyContribution = 1f,
            ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapExposure = 1.1f,
            TonemapWhite = 1.45f,
            SsaoEnabled = true,
            SsrEnabled = true,
            GlowEnabled = true,
            SdfgiEnabled = true,
            SdfgiReadSkyLight = true,
            // Godot: "Occlusion may however introduce dark blotches in certain spots, which may be
            // undesired in mostly outdoor scenes." These maps are outdoor; SSAO already provides
            // contact AO, so keep the SDFGI occlusion pass off. Re-enable with
            // BUSDRIVER_SDFGI_OCCLUSION=1 for A/B.
            SdfgiUseOcclusion = false,
            SdfgiCascades = 5,
            SdfgiMinCellSize = 0.25f,
            SdfgiMaxDistance = 224f,
            SdfgiBounceFeedback = 0.74f,
            SdfgiNormalBias = 0.3f,
            SdfgiEnergy = 1.15f,
        };

        // Dev A/B switches for the screen-space effects (shading artefact triage).
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_NO_SSAO") == "1") {
            environment.SsaoEnabled = false;
        }
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_NO_SSR") == "1") {
            environment.SsrEnabled = false;
        }
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_NO_SDFGI") == "1") {
            environment.SdfgiEnabled = false;
        }
        // SDFGI's occlusion pass is known to introduce "dark blotches" (Godot docs); outdoor scenes
        // already get contact AO from SSAO. Off by default; this switch restores it for A/B.
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_SDFGI_OCCLUSION") == "1") {
            environment.SdfgiUseOcclusion = true;
        }

        return new WorldEnvironment {
            Name = "WorldEnvironment",
            Environment = environment,
        };
    }
}
