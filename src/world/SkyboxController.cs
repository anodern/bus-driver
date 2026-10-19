using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>
/// 三档天空模式（<c>BUSDRIVER_SKY_MODE</c>）：
/// <list type="bullet">
///   <item><b>godot</b>：Godot 自带 <see cref="PhysicalSkyMaterial"/>（项目原有行为）。</item>
///   <item><b>original</b>：用 <c>sky_data.def</c> 的 side/top 贴图复刻原版天空盒观感，
///     作为 <see cref="Godot.Sky"/> 的 shader 材质；环境光/反射也随之来自这张原版天空。</item>
///   <item><b>hybrid</b>（默认）：<see cref="Godot.Environment.Sky"/> 仍是
///     <see cref="PhysicalSkyMaterial"/>（环境光/反射/IBL 来自物理天空），另用一个跟随相机的
///     天空穹顶 mesh 覆盖背景，显示原版 side/top 贴图。</item>
/// </list>
///
/// <para>数据链路：<c>sky_data.def</c> 的 side/top 是 <c>.tobj</c> 路径 →
/// <see cref="TobjFile"/>（内部走 <see cref="BusDriver.Core.GamePaths.Vfs"/> + <see cref="DdsFile"/>）
/// → <see cref="DdsTextureFactory.CreateTexture"/>。尺寸小于 16px 的贴图视为占位/缺失：
/// side 缺失时该预设退化成 PhysicalSky（并告警一次），top 缺失时只画 side、不叠加顶盖。</para>
///
/// <para>说明：本类不改 <see cref="EnvironmentLighting"/>；Lead 在 EnvironmentLighting 的集成点
/// 调用 <see cref="ApplyToEnvironment"/> 即可。</para>
/// </summary>
public static partial class SkyboxController {
    public enum SkyMode {
        Godot,
        Original,
        Hybrid,
    }

    /// <summary>原版天空 shader（<c>shader_type sky</c>）。</summary>
    public const string SkyShaderPath = "res://shaders/sky/original_sky.gdshader";

    /// <summary>hybrid 穹顶 shader（<c>shader_type spatial</c>）。</summary>
    public const string DomeShaderPath = "res://shaders/sky/original_sky_dome.gdshader";

    public const string DomeNodeName = "OriginalSkyDome";
    public const string DomeMetaKey = "busdriver_original_sky_dome";

    /// <summary>贴图短边小于该值即视为数据里的占位图（实测 2x2/4x4）。</summary>
    const int MinTextureSize = 16;

    /// <summary>穹顶半径相对相机远裁剪面的比例（必须 &lt; 1，避免被远平面裁掉）。</summary>
    const float DomeFarScale = 0.85f;

    const float PhysicalTurbidity = 8f;
    const float PhysicalRayleigh = 2.2f;
    const float PhysicalMie = 0.006f;
    const float PhysicalTurbidityOvercast = 14f;
    const float PhysicalMieOvercast = 0.012f;

    static readonly Dictionary<string, SkyEntry> SkyCache = new();
    static readonly Dictionary<string, ShaderMaterial> DomeMaterialCache = new();
    static readonly Dictionary<string, Texture2D?> TextureCache = new();
    static readonly HashSet<string> Warned = new();

    sealed class SkyEntry {
        public Godot.Sky Sky = null!;
        public bool UsedFallback;
        public PhysicalSkyMaterial? Physical;
        public ShaderMaterial? OriginalMaterial;
    }

    // ------------------------------------------------------------------------------------------
    // 模式解析
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// 解析 <c>BUSDRIVER_SKY_MODE=godot|original|hybrid</c>（大小写不敏感）。
    /// 未设置或非法值 → <see cref="SkyMode.Hybrid"/>（非法值告警一次）。
    ///
    /// <para>每次读取都重新解析环境变量，因此运行期改变 <see cref="System.Environment"/> 的值后，
    /// 下一次 <see cref="ApplyToEnvironment"/> / <see cref="EnsureDome"/> 即生效，无需重启。</para>
    /// </summary>
    public static SkyMode Mode {
        get {
            string? raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_SKY_MODE");
            if (string.IsNullOrWhiteSpace(raw)) {
                return SkyMode.Hybrid;
            }
            switch (raw.Trim().ToLowerInvariant()) {
                case "godot":
                    return SkyMode.Godot;
                case "original":
                    return SkyMode.Original;
                case "hybrid":
                    return SkyMode.Hybrid;
                default:
                    WarnOnce("mode:" + raw, $"未知 BUSDRIVER_SKY_MODE=\"{raw}\"，回退 hybrid");
                    return SkyMode.Hybrid;
            }
        }
    }

    // ------------------------------------------------------------------------------------------
    // Sky
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// 按当前 <see cref="Mode"/> 构建（或复用）一个 <see cref="Godot.Sky"/>，<c>RadianceSize=Size256</c>。
    ///
    /// <para><paramref name="usedFallback"/> 为 true 表示：请求了 original/hybrid，
    /// 但 side 贴图缺失/小于 16px/无法解码，只能退回 PhysicalSky（此时视觉上等同 godot 档）。
    /// godot 档本身不算 fallback。</para>
    /// </summary>
    public static Godot.Sky BuildSky(SunDef sun, SkyDef sky, out bool usedFallback) {
        sun ??= new SunDef();
        sky ??= new SkyDef();

        SkyMode mode = Mode;
        Texture2D? side = mode == SkyMode.Godot ? null : GetSkyTexture(sky, sky.SideTexture, "side");
        Texture2D? top = side != null ? GetSkyTexture(sky, sky.TopTexture, "top") : null;

        bool useOriginal = mode == SkyMode.Original && side != null;
        Shader? originalShader = useOriginal ? LoadShader(SkyShaderPath) : null;
        if (useOriginal && originalShader == null) {
            useOriginal = false;
        }
        bool fallback = mode != SkyMode.Godot && side == null;
        if (mode == SkyMode.Original && !useOriginal) {
            fallback = true;
        }
        if (mode == SkyMode.Hybrid && LoadShader(DomeShaderPath) == null) {
            fallback = true;
        }

        string key = $"{mode}|{(useOriginal ? "orig" : "phys")}|{sky.Index}|{sky.SideTexture}|" +
                     $"{sky.TopTexture}|side={side != null}|top={top != null}";

        if (!SkyCache.TryGetValue(key, out SkyEntry? entry)) {
            entry = new SkyEntry {
                UsedFallback = fallback,
            };

            var skyResource = new Godot.Sky {
                RadianceSize = Godot.Sky.RadianceSizeEnum.Size256,
            };

            if (useOriginal) {
                var material = new ShaderMaterial { Shader = originalShader };
                entry.OriginalMaterial = material;
                skyResource.SkyMaterial = material;
            } else {
                var material = new PhysicalSkyMaterial {
                    Turbidity = PhysicalTurbidity,
                    RayleighCoefficient = PhysicalRayleigh,
                    MieCoefficient = PhysicalMie,
                    EnergyMultiplier = 1.2f,
                    GroundColor = new Color(0.15f, 0.13f, 0.11f),
                };
                entry.Physical = material;
                skyResource.SkyMaterial = material;
            }

            entry.Sky = skyResource;
            SkyCache[key] = entry;
        }

        if (entry.OriginalMaterial != null && side != null) {
            ApplyOriginalUniforms(entry.OriginalMaterial, sun, sky, side, top, dome: false);
        }
        if (entry.Physical != null) {
            ApplyPhysicalUniforms(entry.Physical, sun, sky);
        }

        usedFallback = entry.UsedFallback;
        return entry.Sky;
    }

    // ------------------------------------------------------------------------------------------
    // 穹顶节点
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// hybrid 模式下确保 <paramref name="root"/> 下存在一个跟随相机、覆盖整个背景的原版天空穹顶。
    /// 非 hybrid（或 side 贴图缺失）时移除已有穹顶；重复调用幂等（按 meta/名字回找）。
    /// </summary>
    public static void EnsureDome(Node3D root, SunDef sun, SkyDef sky) {
        if (root == null || !GodotObject.IsInstanceValid(root)) {
            return;
        }
        if (Mode != SkyMode.Hybrid) {
            RemoveDome(root);
            return;
        }

        ShaderMaterial? material = BuildDomeMaterial(sun, sky);
        if (material == null) {
            RemoveDome(root);
            return;
        }

        SkyDome? dome = FindDome(root);
        if (dome == null) {
            dome = new SkyDome { Name = DomeNodeName };
            dome.SetMeta(DomeMetaKey, 1);
            root.AddChild(dome);
            dome.SnapToCamera();
        }
        dome.SetDomeMaterial(material);
    }

    /// <summary>移除 <paramref name="root"/> 子树里所有由本类创建的天空穹顶（幂等）。</summary>
    public static void RemoveDome(Node3D root) {
        if (root == null || !GodotObject.IsInstanceValid(root)) {
            return;
        }
        var domes = new List<SkyDome>();
        CollectDomes(root, domes);
        foreach (SkyDome dome in domes) {
            Node? parent = dome.GetParent();
            parent?.RemoveChild(dome);
            dome.QueueFree();
        }
    }

    // ------------------------------------------------------------------------------------------
    // 一站式环境应用（Lead 集成点）
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// 一次调用完成：构建/设置 <c>environment.Sky</c>、<c>BackgroundMode=Sky</c>、
    /// <c>ReflectedLightSource=Sky</c>；hybrid 时维护穹顶，original/godot 时移除穹顶。
    ///
    /// <para>不修改环境光来源（保留 <see cref="EnvironmentLighting"/> 的 Color ambient 决定）、雾、
    /// 曝光或 tonemap。</para>
    /// </summary>
    public static void ApplyToEnvironment(Godot.Environment environment, Node3D root, SunDef sun, SkyDef sky) {
        if (environment == null) {
            return;
        }

        Godot.Sky skyResource = BuildSky(sun, sky, out bool usedFallback);
        environment.Sky = skyResource;
        environment.BackgroundMode = Godot.Environment.BGMode.Sky;
        environment.ReflectedLightSource = Godot.Environment.ReflectionSource.Sky;

        bool wantsDome = Mode == SkyMode.Hybrid && !usedFallback;
        if (wantsDome) {
            EnsureDome(root, sun, sky);
        } else {
            RemoveDome(root);
        }
    }

    // ------------------------------------------------------------------------------------------
    // 材质
    // ------------------------------------------------------------------------------------------

    static void ApplyPhysicalUniforms(PhysicalSkyMaterial material, SunDef sun, SkyDef sky) {
        float peak = EnvironmentLighting.Peak(sun.Diffuse);
        material.EnergyMultiplier = Mathf.Clamp(1.2f * peak / 255f, 0.02f, 1.92f);
        if (EnvironmentLighting.IsOvercast(sky)) {
            material.Turbidity = PhysicalTurbidityOvercast;
            material.MieCoefficient = PhysicalMieOvercast;
        } else {
            material.Turbidity = PhysicalTurbidity;
            material.MieCoefficient = PhysicalMie;
        }
        material.RayleighCoefficient = PhysicalRayleigh;
    }

    static ShaderMaterial? BuildDomeMaterial(SunDef sun, SkyDef sky) {
        Texture2D? side = GetSkyTexture(sky, sky.SideTexture, "side");
        if (side == null) {
            return null;
        }
        Texture2D? top = GetSkyTexture(sky, sky.TopTexture, "top");

        string key = $"{sky.Index}|{sky.SideTexture}|{sky.TopTexture}|top={top != null}";
        if (!DomeMaterialCache.TryGetValue(key, out ShaderMaterial? material)) {
            Shader? shader = LoadShader(DomeShaderPath);
            if (shader == null) {
                return null;
            }
            material = new ShaderMaterial { Shader = shader };
            DomeMaterialCache[key] = material;
        }

        ApplyOriginalUniforms(material, sun, sky, side, top, dome: true);
        return material;
    }

    static void ApplyOriginalUniforms(
        ShaderMaterial material, SunDef sun, SkyDef sky, Texture2D side, Texture2D? top, bool dome) {
        material.SetShaderParameter("side_texture", side);
        material.SetShaderParameter("side_blend_enabled", false);
        material.SetShaderParameter("blend", 0f);
        material.SetShaderParameter("side_u_tiling", EnvFloat("BUSDRIVER_SKY_UTILE", 4f));
        material.SetShaderParameter("side_u_offset", EnvFloat("BUSDRIVER_SKY_UOFFSET", 0f));
        material.SetShaderParameter("horizon_v", EnvFloat("BUSDRIVER_SKY_HORIZON_V", 0.213f));
        material.SetShaderParameter("vertical_slope", EnvFloat("BUSDRIVER_SKY_VSLOPE", 1.04f));

        material.SetShaderParameter("top_enabled", top != null);
        if (top != null) {
            material.SetShaderParameter("top_texture", top);
        }
        material.SetShaderParameter("top_angle_deg", EnvFloat("BUSDRIVER_SKY_TOP_ANGLE", 20f));
        material.SetShaderParameter("top_feather_deg", EnvFloat("BUSDRIVER_SKY_TOP_FEATHER", 20f));
        material.SetShaderParameter("top_radius_deg", EnvFloat("BUSDRIVER_SKY_TOP_RADIUS", 75f));
        material.SetShaderParameter("top_rotation_rad", EnvFloat("BUSDRIVER_SKY_TOP_ROT", 0f));

        Color tint = EnvironmentLighting.ToColor(sun.SkyboxColor);
        material.SetShaderParameter("sky_tint", new Vector3(tint.R, tint.G, tint.B));
        material.SetShaderParameter("sky_energy", SkyEnergy(sun));

        // original 档：Environment 的雾会按 fog_sky_affect 再给 Sky 染一次，这里不重复；
        // hybrid 穹顶是 spatial 材质、关闭了逐距离雾，用一个近似值补回天空被雾色压暗的观感。
        float overcast = dome ? (EnvironmentLighting.IsOvercast(sky) ? 0.85f : 0.25f) : 0f;
        material.SetShaderParameter("overcast_tint", EnvironmentLighting.ToColor(sky.FogColor));
        material.SetShaderParameter("overcast", overcast);

        Vector3 direction = ToDirection(sun.Direction);
        material.SetShaderParameter("sun_direction", direction);
        Color sunColor = EnvironmentLighting.NormalizedColor(sun.Diffuse);
        material.SetShaderParameter("sun_color", new Vector3(sunColor.R, sunColor.G, sunColor.B));
        float diffusePeak = EnvironmentLighting.Peak(sun.Diffuse);
        material.SetShaderParameter("sun_energy", Mathf.Clamp(diffusePeak / 255f, 0f, 2f));
        material.SetShaderParameter("draw_sun", ShouldDrawSun(sun));
        material.SetShaderParameter("sun_radius_deg", EnvFloat("BUSDRIVER_SKY_SUN_RADIUS", 1.1f));
        material.SetShaderParameter("sun_glow", EnvFloat("BUSDRIVER_SKY_SUN_GLOW", 0.35f));
    }

    /// <summary>
    /// 原版天空的整体能量。原版 <c>bus.sky.fx</c> 输出 <c>2·vertexColor·(ambient + diffuse·N·L)</c>；
    /// 天空 mesh 的顶点色是 127/255、法线朝下，直射项为 0，所以只剩 <c>ambient/255</c> 量级。
    /// </summary>
    static float SkyEnergy(SunDef sun) {
        float energy = Mathf.Clamp(EnvironmentLighting.Peak(sun.Ambient) / 255f, 0.15f, 1.5f);
        return EnvFloat("BUSDRIVER_SKY_ENERGY", energy);
    }

    /// <summary>原版只有在 sun_data 指定了太阳模型（<c>/model/flare/sun*.pmd</c>）时才显示太阳。</summary>
    static bool ShouldDrawSun(SunDef sun) {
        string? forced = System.Environment.GetEnvironmentVariable("BUSDRIVER_SKY_SUN");
        if (forced == "0") {
            return false;
        }
        if (forced == "1") {
            return true;
        }
        return !string.IsNullOrWhiteSpace(sun.SunModel) && EnvironmentLighting.Peak(sun.Diffuse) > 8f;
    }

    static Vector3 ToDirection(float[]? values) {
        var direction = new Vector3(
            values is { Length: > 0 } ? values[0] : 0f,
            values is { Length: > 1 } ? values[1] : -1f,
            values is { Length: > 2 } ? values[2] : 0f);
        if (direction.LengthSquared() < 1e-8f) {
            return Vector3.Down;
        }
        return direction.Normalized();
    }

    // ------------------------------------------------------------------------------------------
    // 贴图
    // ------------------------------------------------------------------------------------------

    static Texture2D? GetSkyTexture(SkyDef sky, string? tobjName, string kind) {
        if (string.IsNullOrWhiteSpace(tobjName)) {
            return null;
        }

        string tobjPath = CombineTobjPath(tobjName!);
        if (TextureCache.TryGetValue(tobjPath, out Texture2D? cached)) {
            return cached;
        }

        // VFS 未挂载（或路径错）时不写缓存，等 GameBootstrap 挂载后下一次调用还能重新尝试。
        if (!GamePaths.Vfs.Exists(tobjPath)) {
            WarnOnce("novfs:" + tobjPath,
                $"sky{sky.Index:00} \"{sky.Name}\" {kind} 贴图不在 VFS 中：{tobjPath}" +
                "（VFS 未挂载或路径错误；本次不缓存）");
            return null;
        }

        Texture2D? texture = null;
        try {
            var tobj = new TobjFile(tobjPath);
            DdsImageData? data = tobj.ImageData;
            if (data == null) {
                WarnOnce("missing:" + tobjPath,
                    $"sky{sky.Index:00} \"{sky.Name}\" {kind} 贴图无法解码：{tobjPath}（退化为 PhysicalSky/无顶盖）");
            } else if (data.Width < MinTextureSize || data.Height < MinTextureSize) {
                WarnOnce("small:" + tobjPath,
                    $"sky{sky.Index:00} \"{sky.Name}\" {kind} 贴图是占位图 {data.Width}x{data.Height}：{tobjPath}" +
                    (kind == "side" ? "（该预设退化为 PhysicalSky）" : "（只画 side，不叠加顶盖）"));
            } else {
                texture = DdsTextureFactory.CreateTexture(data, tobjPath);
                if (texture == null) {
                    WarnOnce("create:" + tobjPath,
                        $"sky{sky.Index:00} \"{sky.Name}\" {kind} 贴图创建 ImageTexture 失败：{tobjPath}");
                }
            }
        } catch (Exception e) {
            WarnOnce("error:" + tobjPath,
                $"sky{sky.Index:00} \"{sky.Name}\" {kind} 贴图读取异常：{tobjPath} | {e.Message}");
        }

        TextureCache[tobjPath] = texture;
        return texture;
    }

    static string CombineTobjPath(string tobjName) {
        string prefix = SunSkyDatabase.SkyboxPrefix;
        if (string.IsNullOrEmpty(prefix)) {
            return GamePaths.NormalizeRelativePath(tobjName);
        }
        if (!prefix.EndsWith("/", StringComparison.Ordinal)) {
            prefix += "/";
        }
        string name = tobjName.TrimStart('/');
        return GamePaths.NormalizeRelativePath(prefix + name);
    }

    static Shader? LoadShader(string path) {
        Shader? shader = GD.Load<Shader>(path);
        if (shader == null) {
            WarnOnce("shader:" + path, $"无法加载 shader：{path}");
        }
        return shader;
    }

    // ------------------------------------------------------------------------------------------
    // 节点查找 / 杂项
    // ------------------------------------------------------------------------------------------

    static SkyDome? FindDome(Node node) {
        foreach (Node child in node.GetChildren()) {
            if (child is SkyDome dome && dome.HasMeta(DomeMetaKey)) {
                return dome;
            }
            if (FindDome(child) is { } nested) {
                return nested;
            }
        }
        return null;
    }

    static void CollectDomes(Node node, List<SkyDome> domes) {
        foreach (Node child in node.GetChildren()) {
            if (child is SkyDome dome && dome.HasMeta(DomeMetaKey)) {
                domes.Add(dome);
                continue;
            }
            CollectDomes(child, domes);
        }
    }

    static float EnvFloat(string name, float fallback) {
        string? raw = System.Environment.GetEnvironmentVariable(name);
        if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)) {
            return value;
        }
        return fallback;
    }

    static void WarnOnce(string key, string message) {
        if (!Warned.Add(key)) {
            return;
        }
        GD.Print("SKY_WARN " + message);
        GD.PushWarning("SkyboxController: " + message);
    }

    /// <summary>
    /// hybrid 的天空穹顶：球心每帧跟随当前相机，半径 = 相机远裁剪面 × <see cref="DomeFarScale"/>。
    /// 用 <see cref="Node3D.TopLevel"/> 脱离场景根节点的移动，避免地图/载具带动穹顶。
    /// </summary>
    public sealed partial class SkyDome : Node3D {
        readonly MeshInstance3D _mesh;

        public SkyDome() {
            Name = DomeNodeName;
            TopLevel = true;
            SetProcess(true);

            _mesh = new MeshInstance3D {
                Name = "DomeMesh",
                Mesh = new SphereMesh {
                    Radius = 1f,
                    Height = 2f,
                    RadialSegments = 48,
                    Rings = 24,
                },
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                ExtraCullMargin = 16384f,
            };
            AddChild(_mesh);
        }

        public void SetDomeMaterial(Material material) {
            _mesh.MaterialOverride = material;
        }

        public override void _Process(double delta) {
            SnapToCamera();
        }

        /// <summary>立即把球心贴到当前相机并刷新半径（避免首帧穹顶还停在原点）。</summary>
        public void SnapToCamera() {
            Camera3D? camera = GetViewport()?.GetCamera3D();
            if (camera == null) {
                return;
            }
            float far = camera.Far > 1f ? camera.Far : 4000f;
            float radius = Mathf.Max(far * DomeFarScale, 1f);
            GlobalPosition = camera.GlobalPosition;
            Scale = new Vector3(radius, radius, radius);
        }
    }
}
