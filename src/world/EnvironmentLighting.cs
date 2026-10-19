using Godot;
using BusDriver.Core.fs;

namespace BusDriver.World;

/// <summary>
/// 把 <c>sun_data.def</c> / <c>sky_data.def</c> 的场景光照数据映射到 Godot 的
/// <see cref="DirectionalLight3D"/> + <see cref="WorldEnvironment"/>（P0 版）。
///
/// <para><b>数据列定义</b>（实测见 <c>docs/material-research/01-effect-format.md §10</c>）：</para>
/// <list type="bullet">
///   <item><c>sun_data.def</c> 每行：
///     <c>名称 | ambient | diffuse | specular | environment | skybox 色 | 太阳方向 | lamps | night | 太阳模型</c>。
///     RGB 为 0–255+ 的整数，&gt;255 是原版刻意的 overbright（diffuse 最大 409，如 sun12 的 <c>406 409 397</c>）；
///     太阳方向是<b>世界空间光线传播方向</b>且未归一化（如 <c>0 -0.95 -1</c>）。</item>
///   <item><c>sky_data.def</c> 每行：
///     <c>名称 | 侧面 tobj | 顶面 tobj | 雾色 RGB | 雾密度 | rain | snow</c>；
///     雾密度是原版平方指数雾的密度，实测 0.001~0.014。</item>
/// </list>
///
/// <para><b>映射决策</b>：</para>
/// <list type="number">
///   <item><b>太阳</b>：<c>light_color = normalize(diffuse)</c>（按峰值归一化、保留色相）、
///     <c>light_energy = peak/255</c>。两者相乘正好还原原版 <c>diffuse/255</c> 的线性强度，
///     且 overbright（峰值 &gt; 255）自动表现为 energy &gt; 1（推导见
///     <c>docs/material-research/05-pbr-conversion.md §3.1</c>）。</item>
///   <item><b>太阳方向</b>：Godot 方向光沿节点全局基的 -Z 发射（Godot 文档实测），
///     而原版该列是"光线传播方向"，故只需让节点的 -Z 对准数据向量。</item>
///   <item><b>环境光</b>：原版场景光 = <c>sun.ambient + sun.diffuse·max(N·L,0)</c>（ARB2 顶点程序实测），
///     ambient 来自 sun_data 而不是天空，因此用 <c>AmbientSource.Color</c>；能量取 1.0 时与原版 ambient 项线性等价。</item>
///   <item><b>雾</b>：颜色取 sky_data 的雾色 /255；密度做 <see cref="FogDensityScale"/> 换算（见常量注释）。
///     原版天空盒贴图 P0 不接，天空保留 Godot 的 <see cref="PhysicalSkyMaterial"/>，只做轻微亮度/浑浊度适配。</item>
///   <item><b>不消费的列</b>：<c>sun.specular</c> 落进材质高光/roughness（S1/S3 shader），
///     <c>sun.environment</c> 是 S3 legacy 立方反射的 tint，<c>lamps</c> 是路灯开关（P1 真实灯），
///     <c>sun.night</c> 留给 S4 自发光/亮窗混合——本文件都不直接使用它们。
///     注意 <c>night=true</c> 在数据里有 20 行，包含 <c>city_day_rain</c>/<c>city_morning_*</c> 等白天预设，
///     所以它**不能**用来判断"天黑"；本文件用 diffuse 峰值判断有无直射光。</item>
/// </list>
///
/// <para><b>材质层联动</b>：每次 <see cref="Apply(Node3D, SunDef, SkyDef)"/> 都会把当前预设写入
/// <see cref="MaterialGlobals"/>（<c>SetSunSky</c> + <c>NightBlend</c>），供 S3 的 environment tint
/// 与 S4 的昼夜自发光混合取参；dev 场景可用 <see cref="ApplyDefaults(Node3D)"/> 一行接入默认光照。</para>
///
/// <para><b>待标定</b>：太阳方向符号（截图核对阴影方向与天空太阳位置）、雾密度换算比例、
/// 天空色调（当前仍是物理天空，AgX 下偏灰）、雾对天空的遮盖比例。</para>
/// </summary>
public static class EnvironmentLighting {
    /// <summary>太阳节点名（与 <see cref="OutdoorSceneLighting.CreateSun"/> 的默认名一致，便于复用已有节点）。</summary>
    public const string SunNodeName = "Sun";

    /// <summary>环境节点名（与 <see cref="OutdoorSceneLighting.CreateWorldEnvironment"/> 的默认名一致）。</summary>
    public const string WorldEnvironmentNodeName = "WorldEnvironment";

    /// <summary>本类创建/接管的节点元数据标记；同名冲突等极端情况下靠它幂等回找，避免重复创建。</summary>
    public const string MetaKey = "env_lit";

    /// <summary>
    /// 原版平方指数雾 → Godot 指数雾的密度换算系数。
    ///
    /// <para>原版（ARB2 顶点/片元程序实测）：<c>vis = exp(-(density·d)²)</c>，d 为视图空间深度；
    /// Godot 指数雾：<c>fog = 1-exp(-density_g·d)</c>。两条曲线无法完全同形（exp² vs exp），
    /// 标定场景 <c>scenes/dev/ColorCalibration.tscn</c> 实测（sky00 ρ=0.0015、线性 tonemap）：
    /// 原版半雾距离 555 m，Godot 取 <c>density_g = 0.8326·ρ</c> 时半雾距离正好 555 m
    /// （d=50/200/800/1200 m 雾因子：原版 0.006/0.086/0.763/0.961，Godot 0.061/0.221/0.632/0.777）。
    /// 旧值 1.45 在 200 m 处已 0.35（原版 0.086），是此前场景"发灰/太雾"的主因；现取半雾距离匹配值 0.83。
    /// 需要逐像素精确时由 P1 的 exp² 雾覆写 shader 的 <c>FOG</c> 内建（暂未启用）。</para>
    /// </summary>
    public const float FogDensityScale = 0.83f;

    /// <summary>
    /// 晴天/薄雾时雾对天空的遮盖比例：只轻微染地平线，保留物理天空的蓝天（P0 折中值，待截图/标定）。
    /// </summary>
    public const float FogSkyAffectClear = 0.35f;

    /// <summary>阴雨/浓雾时让雾完全吞没天空（原版这些天气的天空图本身就是雾色，观感一致）。</summary>
    public const float FogSkyAffectOvercast = 1f;

    /// <summary>视为"浓雾/阴雨天"的雾密度阈值（sky_data 实测：pure_fog 0.0050、rain 0.0080、bad 0.0140）。</summary>
    public const float OvercastFogDensity = 0.0045f;

    /// <summary>
    /// <see cref="Peak"/> 全零时返回 1，所以"太阳无直射"（如 sun8 city_night 的 <c>0 0 0</c>）的判定是峰值 ≤ 1；
    /// 此时 light_energy ≈ 1/255，可视为无光，顺便关掉阴影省一次联级 shadow pass。
    /// （节点本身不要隐藏：PhysicalSkyMaterial 靠场景里的方向光取太阳方位，隐藏会丢失天空太阳位置。）
    /// </summary>
    const float SunPeakNoDirectLight = 1f;

    /// <summary>数据表缺失/索引越界时的内置兜底太阳（数值取自 sun_data 的 sun0 <c>city_day_clear</c>）。</summary>
    static readonly SunDef FallbackSun = new() {
        Index = 0,
        Name = "fallback/city_day_clear",
        Ambient = [143, 143, 124],
        Diffuse = [255, 255, 255],
        Specular = [300, 300, 300],
        Environment = [255, 255, 255],
        SkyboxColor = [255, 255, 255],
        Direction = [0f, -0.95f, -1f],
    };

    /// <summary>数据表缺失/索引越界时的内置兜底天空（数值取自 sky_data 的 sky00 <c>clear</c>）。</summary>
    static readonly SkyDef FallbackSky = new() {
        Index = 0,
        Name = "fallback/clear",
        FogColor = [140, 133, 154],
        FogDensity = 0.0015f,
    };

    // ------------------------------------------------------------------------------------------
    // 创建
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// 按 sun_data 预设创建太阳：以 <see cref="OutdoorSceneLighting.CreateSun"/> 的现代默认参数
    /// （4 级联阴影、角径、阴影距离、SkyMode 等）为基底，只覆盖数据列对应的颜色/能量/方向/阴影开关。
    /// </summary>
    public static DirectionalLight3D CreateSun(SunDef sun) {
        DirectionalLight3D light = OutdoorSceneLighting.CreateSun();
        ApplySun(light, sun);
        return light;
    }

    /// <summary>把 sun_data 的颜色/能量/方向覆盖到现有方向光上（<see cref="CreateSun"/> 与幂等刷新共用）。</summary>
    public static void ApplySun(DirectionalLight3D light, SunDef sun) {
        float peak = Peak(sun.Diffuse);
        light.LightColor = NormalizedColor(sun.Diffuse); // 峰值归一化，保留 diffuse 的色相
        light.LightEnergy = peak / 255f;                 // 线性等价；overbright 峰值 409 → 1.60
        light.Transform = new Transform3D(ToLightBasis(sun.Direction), Vector3.Zero);
        light.ShadowEnabled = peak > SunPeakNoDirectLight; // 夜间无直射时不再渲染级联阴影
    }

    /// <summary>
    /// 按 sun/sky 预设创建 WorldEnvironment：以 <see cref="OutdoorSceneLighting.CreateWorldEnvironment"/>
    /// 的现代画质参数（Sky / AgX tonemap / SDFGI / SSAO / SSR / Glow）为基底，覆盖环境光/雾/天空色调。
    /// </summary>
    public static WorldEnvironment CreateWorldEnvironment(SunDef sun, SkyDef sky) {
        WorldEnvironment node = OutdoorSceneLighting.CreateWorldEnvironment();
        if (node.Environment is { } environment) {
            ApplyEnvironment(environment, sun, sky);
            // 天空盒三档（original / godot / hybrid）。这里没有场景根节点：hybrid 的穹顶要等
            // 场景侧调用 Apply(root, …) 时再挂；此处先给出对应模式的 Sky 资源（hybrid 用物理天空）。
            SkyboxController.ApplyToEnvironment(environment, null!, sun, sky);
        }
        return node;
    }

    /// <summary>
    /// 把 sun/sky 预设覆盖到现有 <see cref="Godot.Environment"/> 上
    /// （<see cref="CreateWorldEnvironment"/> 与幂等刷新共用；保留场景原有的 tonemap/SDFGI/SSAO 等开关）。
    /// </summary>
    public static void ApplyEnvironment(Godot.Environment environment, SunDef sun, SkyDef sky) {
        // —— 环境光：原版场景光 = sun.ambient + sun.diffuse·max(N·L,0)，ambient 来自 sun_data 而非天空。
        //    Godot 的 Color 环境光只有在 ambient_light_sky_contribution < 1 时才生效，
        //    而 OutdoorSceneLighting 基底是 1.0（纯 Sky 环境光），所以这里必须显式归零。
        //    能量 1.0 时与原版 ambient 项线性等价（docs/material-research/05-pbr-conversion.md §3.1）。
        // 夜间预设（sun.diffuse = 0，如 city_night/rain）没有直射太阳，只有 ambient + 原版自发光材质。
        // P0 尚未做路灯/地面光池（P1），先给夜间环境光与曝光一档补偿，避免整张地图死黑。
        int diffusePeak = 0;
        foreach (int channel in sun.Diffuse) {
            diffusePeak = Math.Max(diffusePeak, channel);
        }
        bool night = diffusePeak <= 51; // < 0.2 in normalized units
        environment.AmbientLightSource = Godot.Environment.AmbientSource.Color;
        environment.AmbientLightColor = ToColor(sun.Ambient);
        environment.AmbientLightEnergy = night ? 1.8f : 1f;
        environment.AmbientLightSkyContribution = 0f;
        environment.TonemapExposure = night ? 1.35f : 1.1f;

        // —— 雾：颜色直接 /255；密度按 FogDensityScale 换算成 Godot 指数雾密度。
        //    调试开关：BUSDRIVER_NO_FOG=1 关闭环境雾；BUSDRIVER_FOG_SCALE=<float> 覆盖密度比例（标定用）。
        bool noFog = System.Environment.GetEnvironmentVariable("BUSDRIVER_NO_FOG") == "1";
        environment.FogEnabled = !noFog;
        environment.FogMode = Godot.Environment.FogModeEnum.Exponential;
        environment.FogLightColor = ToColor(sky.FogColor);
        float fogScale = FogDensityScale;
        if (float.TryParse(System.Environment.GetEnvironmentVariable("BUSDRIVER_FOG_SCALE"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float envScale)) {
            fogScale = envScale;
        }
        environment.FogDensity = fogScale * Mathf.Max(0f, sky.FogDensity);
        // 天空遮盖：晴天保留物理天空；阴雨/浓雾时让雾吞没天空（原版这些天气的天空图本身即雾色）。
        environment.FogSkyAffect = IsOvercast(sky) ? FogSkyAffectOvercast : FogSkyAffectClear;

        ApplySkyTone(environment, sun, sky);

        // —— 调试/标定开关（P1 色彩标定）：BUSDRIVER_TONEMAP=linear 关闭 AgX 用于线性核对；
        //    BUSDRIVER_EXPOSURE=<float> 覆盖曝光。默认保持 AgX（现代观感）。
        string? tonemap = System.Environment.GetEnvironmentVariable("BUSDRIVER_TONEMAP");
        if (!string.IsNullOrWhiteSpace(tonemap) &&
            tonemap.Trim().Equals("linear", System.StringComparison.OrdinalIgnoreCase)) {
            environment.TonemapMode = Godot.Environment.ToneMapper.Linear;
            environment.TonemapExposure = 1f;
            environment.TonemapWhite = 1f;
        }
        if (float.TryParse(System.Environment.GetEnvironmentVariable("BUSDRIVER_EXPOSURE"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float exposure)) {
            environment.TonemapExposure = exposure;
        }
        // Godot 4.6 AgX 的白点是独立的 TonemapAgxWhite（默认 16.29），TonemapWhite 对 AgX 无效。
        // 标定场景实测：默认白点下 80% 反照率屏幕 0.796（线性目标 0.906），高光偏压；
        // agx_white=1.45 时恢复到 0.842。默认保留 AgX 标准观感，需要更亮的高光时用环境变量覆盖。
        if (float.TryParse(System.Environment.GetEnvironmentVariable("BUSDRIVER_AGX_WHITE"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float agxWhite)) {
            environment.TonemapAgxWhite = agxWhite;
        }
    }

    // ------------------------------------------------------------------------------------------
    // 幂等应用（按名字查找已有节点，存在则更新，不存在则创建）
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// 把 sun/sky 预设应用到 <paramref name="root"/> 下：按名字找已有 "Sun"/"WorldEnvironment" 节点，
    /// 存在则原地更新（太阳的 Transform/LightColor/LightEnergy，Environment 的环境光/雾/天空），
    /// 不存在则用 <see cref="CreateSun"/> / <see cref="CreateWorldEnvironment"/> 新建并 AddChild。
    ///
    /// <para>幂等：本类接管/创建的节点都带 <see cref="MetaKey"/> 元数据；即使节点挂在子容器下、
    /// 或因同名被 Godot 自动改名，下一次调用也能找回同一节点，不会重复创建。
    /// 可在任务切换、到站切换 <c>sun_idx/sky_idx</c>、昼夜/天气切换时反复调用。</para>
    /// </summary>
    public static void Apply(Node3D root, SunDef sun, SkyDef sky) {
        if (root == null) {
            GD.PushError("EnvironmentLighting.Apply: root 为 null，跳过");
            return;
        }
        ApplySunNode(root, sun);
        ApplyWorldEnvironmentNode(root, sun, sky);
        ApplySkybox(root, sun, sky);
        SyncMaterialGlobals(sun, sky);
    }

    /// <summary>
    /// 场景侧天空盒应用：original 档替换成原版贴图 Sky shader；godot 档保持
    /// <see cref="PhysicalSkyMaterial"/>；hybrid 档用物理天空做光照/反射、另在场景里挂一只
    /// 跟随相机的原版天空穹顶（见 <see cref="SkyboxController"/>）。
    /// 切换模式/预设后重复调用幂等。
    /// </summary>
    static void ApplySkybox(Node3D root, SunDef sun, SkyDef sky) {
        WorldEnvironment? node = FindExisting<WorldEnvironment>(root, WorldEnvironmentNodeName);
        if (node?.Environment is not { } environment) {
            return;
        }
        SkyboxController.ApplyToEnvironment(environment, root, sun, sky);
        // controller 可能刚换成 PhysicalSkyMaterial；再跑一次物理天空适配（非物理 Sky 会自行跳过）。
        ApplySkyTone(environment, sun, sky);
    }

    /// <summary>
    /// 按任务/场景的 <c>sun_idx</c>/<c>sky_idx</c>（route SII 的 <c>sun_idx[i]</c>/<c>sky_idx[i]</c>）
    /// 应用预设。索引越界或数据表为空时回退到 <c>sun[0]</c>/<c>sky[0]</c>（内置 sun0/sky00 兜底值）并告警。
    /// </summary>
    public static void Apply(Node3D root, int sunIndex, int skyIndex) {
        if (root == null) {
            GD.PushError("EnvironmentLighting.Apply: root 为 null，跳过");
            return;
        }
        Apply(root, ResolveSun(sunIndex), ResolveSky(skyIndex));
    }

    /// <summary>
    /// dev 场景一行接入：应用数据表默认预设（<c>sun_data.def</c> 的 sun0 + <c>sky_data.def</c> 的 sky00），
    /// 等价于 <c>Apply(root, 0, 0)</c>（<see cref="SunSkyDatabase.TryGetSun"/>/<see cref="SunSkyDatabase.TryGetSky"/>
    /// 内部解析 + 越界/缺表回退逻辑一致），并把当前预设同步给 <see cref="MaterialGlobals"/>。
    /// </summary>
    public static void ApplyDefaults(Node3D root) {
        if (root == null) {
            GD.PushError("EnvironmentLighting.ApplyDefaults: root 为 null，跳过");
            return;
        }
        Apply(root, ResolveSun(0), ResolveSky(0));
    }

    /// <summary>
    /// 把当前预设同步给材质层全局参数（<see cref="MaterialGlobals"/>）：
    /// <c>SetSunSky</c> 供 S3 legacy 反射 tint / 水面等 shader 取 environment 与天空数据；
    /// <c>NightBlend</c> 是 S4 亮窗/灯具"白天受光 ↔ 夜间自发光"的混合系数（<c>sun.night</c> 列，
    /// 注意它不等于"天黑"，只是原版的夜景材质状态标记，见类注释）。
    /// </summary>
    static void SyncMaterialGlobals(SunDef sun, SkyDef sky) {
        MaterialGlobals.SetSunSky(sun, sky);
        MaterialGlobals.NightBlend = sun.Night ? 1f : 0f;

        // 路灯开关来自 sun_data 的 "lamps" 列（不是 night；night 含雨天/清晨等仅影响材质状态）。
        // 调试：BUSDRIVER_LAMPS=1/0 强制开/关。
        bool lamps = sun.Lamps;
        string? lampsOverride = System.Environment.GetEnvironmentVariable("BUSDRIVER_LAMPS");
        if (lampsOverride == "1") {
            lamps = true;
        } else if (lampsOverride == "0") {
            lamps = false;
        }
        MaterialGlobals.LampsOn = lamps;
    }

    static void ApplySunNode(Node3D root, SunDef sun) {
        DirectionalLight3D? light = FindExisting<DirectionalLight3D>(root, SunNodeName);
        if (light == null) {
            light = CreateSun(sun);
            AddChildMarked(root, light);
            return;
        }
        ApplySun(light, sun);
        light.SetMeta(MetaKey, 1);
    }

    static void ApplyWorldEnvironmentNode(Node3D root, SunDef sun, SkyDef sky) {
        WorldEnvironment? node = FindExisting<WorldEnvironment>(root, WorldEnvironmentNodeName);
        if (node == null) {
            node = CreateWorldEnvironment(sun, sky);
            AddChildMarked(root, node);
            return;
        }
        // 场景里已有 WorldEnvironment 但没配 Environment 资源：先用基底补一个，再按数据覆盖。
        Godot.Environment environment = node.Environment ?? OutdoorSceneLighting.CreateWorldEnvironment().Environment!;
        node.Environment = environment;
        ApplyEnvironment(environment, sun, sky);
        node.SetMeta(MetaKey, 1);
    }

    /// <summary>
    /// 按名字找已有节点：直接子节点 → 递归同名 → 带 <see cref="MetaKey"/> 标记的同类节点。
    /// 递归查找用 <c>owned: false</c>，否则运行期创建（没有 Owner）的节点会被跳过。
    /// 注意 <see cref="WorldEnvironment"/> 在 Godot 里继承 <see cref="Node"/> 而非 <see cref="Node3D"/>，故约束用 Node。
    /// </summary>
    static T? FindExisting<T>(Node root, string name) where T : Node {
        if (root.GetNodeOrNull(name) is T direct) {
            return direct;
        }
        if (root.FindChild(name, recursive: true, owned: false) is T nested) {
            return nested;
        }
        return FindMarked<T>(root);
    }

    static T? FindMarked<T>(Node node) where T : Node {
        foreach (Node child in node.GetChildren()) {
            if (child is T typed && typed.HasMeta(MetaKey)) {
                return typed;
            }
            if (FindMarked<T>(child) is { } nested) {
                return nested;
            }
        }
        return null;
    }

    static void AddChildMarked(Node root, Node child) {
        // 同名但类型不符（例如场景里另有叫 "Sun" 的装饰节点）时 Godot 会自动改名（Sun2…）；
        // 提前告警便于排查，后续 Apply 仍能通过 meta 标记找回，不会重复创建。
        if (root.GetNodeOrNull(child.Name.ToString()) != null) {
            GD.PushWarning($"EnvironmentLighting: \"{root.Name}\" 下已有同名节点 \"{child.Name}\"（类型不符），Godot 将自动改名");
        }
        child.SetMeta(MetaKey, 1);
        root.AddChild(child);
    }

    static SunDef ResolveSun(int sunIndex) {
        if (SunSkyDatabase.TryGetSun(sunIndex, out SunDef sun)) {
            return sun;
        }
        var suns = SunSkyDatabase.Suns;
        GD.PushWarning(suns.Count > 0
            ? $"EnvironmentLighting: sun_idx {sunIndex} 越界（sun_data 共 {suns.Count} 条），回退到 sun[0] \"{suns[0].Name}\""
            : $"EnvironmentLighting: sun_idx {sunIndex} 越界且 sun_data 表为空（{SunSkyDatabase.LastError}），使用内置安全默认值");
        return suns.Count > 0 ? suns[0] : FallbackSun;
    }

    static SkyDef ResolveSky(int skyIndex) {
        if (SunSkyDatabase.TryGetSky(skyIndex, out SkyDef sky)) {
            return sky;
        }
        var skies = SunSkyDatabase.Skies;
        GD.PushWarning(skies.Count > 0
            ? $"EnvironmentLighting: sky_idx {skyIndex} 越界（sky_data 共 {skies.Count} 条），回退到 sky[0] \"{skies[0].Name}\""
            : $"EnvironmentLighting: sky_idx {skyIndex} 越界且 sky_data 表为空（{SunSkyDatabase.LastError}），使用内置安全默认值");
        return skies.Count > 0 ? skies[0] : FallbackSky;
    }

    // ------------------------------------------------------------------------------------------
    // 映射辅助
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// 0–255+ 的整数 RGB → Godot <see cref="Color"/>（除以 255，<b>不 clamp</b>，保留 &gt;1 的 overbright）。
    /// 用于雾色/环境光等"按原值线性使用"的列；太阳 diffuse 走 <see cref="NormalizedColor"/>。
    /// </summary>
    public static Color ToColor(int[] rgb) {
        return new Color(Channel(rgb, 0) / 255f, Channel(rgb, 1) / 255f, Channel(rgb, 2) / 255f);
    }

    /// <summary>
    /// RGB 峰值（0–255+）。全零（或数据缺失）时返回 1，作为归一化分母与能量分母的安全下限。
    /// </summary>
    public static float Peak(int[] rgb) {
        return Mathf.Max(1f, Mathf.Max(Channel(rgb, 0), Mathf.Max(Channel(rgb, 1), Channel(rgb, 2))));
    }

    /// <summary>
    /// 峰值归一化到 0..1 的颜色（保留色相；亮度交给 light_energy / ambient_energy 承担）。
    /// 与原版强度换算的推导见 <c>docs/material-research/05-pbr-conversion.md §3.1</c>。
    /// </summary>
    public static Color NormalizedColor(int[] rgb) {
        float peak = Peak(rgb);
        return new Color(Channel(rgb, 0) / peak, Channel(rgb, 1) / peak, Channel(rgb, 2) / peak);
    }

    /// <summary>sky_data 的雾密度 → Godot 指数雾密度（换算依据见 <see cref="FogDensityScale"/>）。</summary>
    public static float GodotFogDensity(SkyDef sky) => FogDensityScale * Mathf.Max(0f, sky.FogDensity);

    /// <summary>阴雨/下雪或浓雾天气（sky_data 的 rain/snow 标记与雾密度）。</summary>
    public static bool IsOvercast(SkyDef sky) => sky.Rain || sky.Snow || sky.FogDensity >= OvercastFogDensity;

    /// <summary>
    /// sun.Direction（世界空间光线传播方向，未归一化）→ 方向光节点的基。
    ///
    /// <para>Godot <see cref="DirectionalLight3D"/> 沿节点全局基的 -Z 发射（Godot 文档实测），
    /// <c>Basis.LookingAt</c> 生成的基让 -Z 指向给定方向，所以光传播方向 = sun.Direction。
    /// 该基只决定旋转，方向光忽略位置。</para>
    ///
    /// <para><b>符号待截图标定</b>：若白天截图里阴影方向 / 天空太阳位置与数据预期相反，
    /// 说明该列语义是"太阳位置方向"而非"光线传播方向"，把输入取反即可（其余逻辑不变）。</para>
    /// </summary>
    static Basis ToLightBasis(float[] direction) {
        var dir = new Vector3(Channel(direction, 0), Channel(direction, 1), Channel(direction, 2));
        if (dir.LengthSquared() < 1e-8f) {
            dir = Vector3.Down; // 数据异常兜底：正上方直射
        }
        dir = dir.Normalized();
        // LookingAt 要求 up 与目标方向不平行；数据方向基本都在 -Y 半球，仍做退化兜底。
        Vector3 up = Mathf.Abs(dir.Dot(Vector3.Up)) > 0.999f ? Vector3.Back : Vector3.Up;
        return Basis.LookingAt(dir, up);
    }

    /// <summary>
    /// 物理天空的轻量适配（P0 不接原版天空盒贴图，见计划 P0-A ⑦；P1 换成采样原版 skybox 的 Sky shader）。
    ///
    /// <para>Godot 的 <see cref="PhysicalSkyMaterial"/> 会自动把场景里第一个 SkyMode 含 Sky 的方向光当太阳，
    /// 所以太阳方向/颜色正确后，昼夜与晨昏色温已由物理散射给出。这里只做两件事：
    /// ① 按 sun.diffuse 峰值缩放天空整体能量（阴天/夜晚太阳暗 → 天空也暗，避免天空比场景还亮）；
    /// ② 阴雨浓雾时提高浑浊度，让天空偏灰并与雾色更接近。</para>
    ///
    /// <para>基底值来自 <see cref="OutdoorSceneLighting.CreateWorldEnvironment"/>（EnergyMultiplier 1.2 /
    /// Turbidity 8 / MieCoefficient 0.006）。天空色调本身是 P0 待标定项（AgX 下会偏灰）。</para>
    /// </summary>
    static void ApplySkyTone(Godot.Environment environment, SunDef sun, SkyDef sky) {
        if (environment.Sky?.SkyMaterial is not PhysicalSkyMaterial material) {
            return; // 场景自带非物理天空（例如原版天空图 shader）：不干预
        }
        float peak = Peak(sun.Diffuse);
        // 按峰值线性缩放，下限 0.02 保留微光避免夜间死黑，上限 1.92 对应最亮 overbright（409/255）。
        material.EnergyMultiplier = Mathf.Clamp(1.2f * peak / 255f, 0.02f, 1.92f);
        if (IsOvercast(sky)) {
            material.Turbidity = 14f;
            material.MieCoefficient = 0.012f;
        } else {
            material.Turbidity = 8f;
            material.MieCoefficient = 0.006f;
        }
    }

    static int Channel(int[]? rgb, int index) {
        return rgb != null && index >= 0 && index < rgb.Length ? rgb[index] : 0;
    }

    static float Channel(float[]? values, int index) {
        return values != null && index >= 0 && index < values.Length ? values[index] : 0f;
    }
}
