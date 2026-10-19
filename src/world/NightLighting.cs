using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>
/// 路灯夜景照明：真实灯光（<see cref="OmniLight3D"/>）+ 原版 flare 光晕（<see cref="Sprite3D"/>）。
///
/// <para><b>数据来源</b>：<c>sun_data.def</c> 的 <c>lamps</c> 列是原版的开灯预设，已由
/// <c>EnvironmentLighting</c> 写进 <see cref="MaterialGlobals.LampsOn"/>（调试可用
/// <c>BUSDRIVER_LAMPS=1/0</c> 强制开/关）。路灯本体不是独立对象，而是走 sign 系统生成：
/// <c>base/def/world/sign.def</c> 的 sign0/sign6..13 指向 <c>/model/lamp/lamp1..9.pmd</c>，
/// 由 <see cref="SignSpawner"/> 的 <c>RoadSideSigns</c>（每条道路左右侧的
/// <c>modelNum/modelOffset/modelDistance</c> 重复行）与随机街具生成到道路 origin 上。</para>
///
/// <para><b>灯位 = 原版 flare 挂点</b>：lamp1..9 的 PMG 里都有名字含 <c>flare</c> 的 locator
/// （<c>flare.lamp</c>/<c>flare.lamp.small</c>/<c>flare.lamp_pair</c>），原版 flare 就是从这些点
/// 挂出来的，因此灯位直接取 locator 位置（模型局部空间，holder 直接包含模型节点，二者一致）。
/// <b>每个 flare locator 各一盏灯 + 一个光晕</b>：lamp1/4/7/9 是双臂灯、各有 2 个同名 locator，
/// 左右灯头都会点亮；<see cref="LampEnergy"/> 是<b>每根灯杆的总能量</b>，按 locator 数均分
/// （双臂各 4.5，单臂仍为 9）。模型没有 locator 或读取失败时才回退到旧的"模型局部 AABB 顶端"
/// 放一盏满能量灯，并只告警一次（避免 2000+ 实例刷屏）。</para>
///
/// <para><b>原版 flare 光晕</b>：locator 名映射到原版 flare 模型
/// （<c>flare.lamp</c>→<c>/model/flare/lamp_flare.pmd</c>、<c>flare.lamp.small</c>→
/// <c>lamp_flare_small.pmd</c>、<c>flare.lamp_pair</c>→<c>lamp_flare_pair.pmd</c>、
/// <c>flare.lamp_red</c>→<c>lamp_flare_red.pmd</c>）。这些模型共用 <c>/model/flare/flare.dds</c>
/// 图集，PMG 的 UV 只圈出其中一条带。这里为每个灯位加一个 <see cref="Sprite3D"/>：用图集像素坐标
/// 的 <see cref="Sprite3D.RegionRect"/> 取同一条带，<c>FixedSize</c> 保持屏幕像素尺寸（原版 flare
/// 的大小按屏幕像素定义，见 <c>base/def/world/model.def</c> 的 400 px），并用无光照 + 加法混合的
/// <see cref="StandardMaterial3D"/> 还原"灯位处的发光光晕"。</para>
///
/// <para><b>图集条带（V 轴方向）</b>：PMG 的 UV 以 V=0 为纹理底部，而 DDS 解码
/// （<see cref="DdsFile"/>，会纵向翻转）与网格构建（<c>PmgMeshBuilder</c> 里 UV.y 取负）都按
/// "Godot 纹理从上到下"约定处理；所以 PMG UV → Godot 纹理像素的换算是
/// <c>x = u·W</c>、<c>y = (1−v)·H</c>。例如 <c>lamp_flare.pmg</c> 的 V 0..0.25 对应纹理
/// 底部四分之一（y = 0.75H..H），正是那条暖白宽光晕；条带由模型 UV 反推而非写死，红色 flare
/// 的其它条带也能直接用。可用截图复核（见 <c>BUSDRIVER_LAMP_GLOW_SIZE</c>）。</para>
///
/// <para><b>方形面片</b>：原版 flare 模型都是正方形四边面（lamp_flare 25×25、small 15×15），
/// 但图集条带是 2:1；原版把它贴到方形面上时会纵向拉回。Sprite3D 的 Region 面片按条带像素比例
/// 生成，所以这里把节点 Y 缩放设为"条带宽/高"，还原原版方形面片的观感。</para>
///
/// <para><b>挂接点</b>：<see cref="SignSpawner"/> 在 <c>holder.AddChild(model)</c> 之后调用
/// <see cref="AttachToSign"/>，灯光与光晕都挂在 sign 的 holder 上（用 holder 局部坐标）。因此它们
/// 跟随道路 origin/chunk 流式加载卸载，也会跟着 <c>fall = true</c> 的路灯刚体一起被撞倒。</para>
///
/// <para><b>与光斑的关系</b>：本类只加光源与光晕；<see cref="SignSpawner.AddLampDecal"/> 的加法
/// 贴花默认跟随 <see cref="MaterialGlobals.LampsOn"/>（白天灯灭时隐藏），可用
/// <c>BUSDRIVER_LAMP_DECALS=1/0</c> 强制常显/隐藏做 A/B。夜景下贴花 + 真实灯仍可能叠加偏亮，
/// 亮度标定留待截图验证（见 docs）。</para>
/// </summary>
public static class NightLighting {
    /// <summary>
    /// 灯光节点基础名（对外语义保留）。实际节点按 <c>LampLight_{index}</c> 命名，index 对应
    /// locator 优先级排序后的序号（0 起）；旧版固定名 <c>LampLight</c> 视为 index 0，幂等时
    /// 复用并改名。前缀 <see cref="LightNodePrefix"/> 也用于清理 locator 变少后的多余节点。
    /// </summary>
    public const string LightNodeName = "LampLight";

    /// <summary>灯光节点名前缀：<c>LampLight_0</c>、<c>LampLight_1</c>…（由 <see cref="LightNodeName"/> 加下划线）。</summary>
    public const string LightNodePrefix = LightNodeName + "_";

    /// <summary>
    /// 光晕节点基础名。实际节点按 <c>LampFlare_{index}</c> 命名，index 与同位置的灯光一致；
    /// 旧版固定名 <c>LampFlare</c> 视为 index 0。
    /// </summary>
    public const string FlareNodeName = "LampFlare";

    /// <summary>光晕节点名前缀：<c>LampFlare_0</c>、<c>LampFlare_1</c>…。</summary>
    public const string FlareNodePrefix = FlareNodeName + "_";

    /// <summary>holder 上的元数据标记：1 = 这盏路灯已经点亮（含灯光/光晕节点已存在的情况）。</summary>
    public const string LitMetaKey = "lamp_lit";

    /// <summary>回退灯位在模型 AABB 顶端下方多少米（灯罩不是无限薄，往下 0.2 m 落在灯头内）。</summary>
    const float HeadDrop = 0.2f;

    /// <summary>暖白路灯色（约 3700K），与 <c>lampN</c> 贴花的暖色光池一致。</summary>
    static readonly Color LampColor = new(1.0f, 0.84f, 0.62f);

    /// <summary>
    /// flare 光晕的暖白色：flare 贴图本身偏黄，乘一个暖白让灯下更接近钠灯/暖白灯。
    /// 加法混合下颜色直接叠加，夜景截图里 400 px 光晕 + AgX/Bloom 会糊成一大团，
    /// 因此亮度压到 0.62 左右（仍偏暖），配合下面的默认 PixelSize 0.0007（约 125 px）。
    /// </summary>
    static readonly Color FlareColor = new(0.80f, 0.62f, 0.42f);

    /// <summary>
    /// <b>每根灯杆的总能量</b>（不是每个灯头的能量）。lamp1..9 实测灯头高 15–20 m（lamp3 例外
    /// 5.6 m），2.0 时灯下路面照度仅 ~0.09，夜景截图标定后提到 9.0；双臂灯按 locator 数均分
    /// （2 个灯头各 4.5，单臂灯仍为 9）。可用 <c>BUSDRIVER_LAMP_ENERGY</c> 覆盖做 A/B。
    /// </summary>
    static readonly float LampEnergy = EnvFloat("BUSDRIVER_LAMP_ENERGY", 9f);

    /// <summary>
    /// 光程 = 灯高 × 该系数（高杆灯照得更远，矮的庭院灯照得近）。灯高优先取 locator.y；
    /// 没有 locator 时取模型局部 AABB 高度。
    /// </summary>
    static readonly float RangePerModelHeight = EnvFloat("BUSDRIVER_LAMP_RANGE_SCALE", 2.4f);

    /// <summary>光程下限：模型很小/无网格时仍要照亮灯下路面。</summary>
    const float MinRange = 8f;

    /// <summary>光程上限：避免单个高杆灯把整个 cluster 的灯光预算吃掉。</summary>
    static readonly float MaxRange = EnvFloat("BUSDRIVER_LAMP_RANGE_MAX", 45f);

    /// <summary>距离衰减指数（Godot omni_attenuation）：标定用，默认保持 1.0。</summary>
    static readonly float LampAttenuation = EnvFloat("BUSDRIVER_LAMP_ATTENUATION", 1.0f);

    /// <summary>
    /// 阴影默认关。bus1 实测约 2332 个路侧实例（大部分是路灯），逐灯阴影在灯多时开销很大，
    /// 且路灯本身的高频阴影对夜景观感贡献有限；需要时用 <c>BUSDRIVER_LAMP_SHADOWS=1</c> 打开对比。
    /// </summary>
    static readonly bool ShadowsEnabled =
        System.Environment.GetEnvironmentVariable("BUSDRIVER_LAMP_SHADOWS") == "1";

    /// <summary>bounds 无效（模型没有网格）且没有 locator 时的灯头位置：按常见 4 m 高路灯估算。</summary>
    static readonly Vector3 FallbackHeadPosition = new(0f, 4f, 0f);

    // ---------------------------------------------------------------------
    // 原版 flare 光晕
    // ---------------------------------------------------------------------

    /// <summary>原版 flare 图集：lamp_flare* 模型都采样同一张 <c>flare.dds</c> 的不同条带。</summary>
    const string FlareAtlasPath = "/model/flare/flare.dds";

    /// <summary>
    /// 光晕默认 PixelSize。原版 flare 按屏幕像素定大小（<c>model.def</c> 注释里的 400 px）：
    /// 1080p、75° 竖直 FOV 下 1 m ≈ 1080 / (2·tan(37.5°)) ≈ 704 px，而图集条带宽 256 px，
    /// 256 × 0.0022 × 704 ≈ 396 px（再把 Y 拉成方形后约 400×400 px）。用
    /// <c>BUSDRIVER_LAMP_GLOW_SIZE</c> 覆盖（建议 0.002–0.006），截图标定用。
    /// </summary>
    const float DefaultGlowPixelSize = 0.0007f;

    /// <summary>光晕 PixelSize（世界单位/纹理像素，FixedSize 下等价于屏幕像素比例）。</summary>
    static readonly float GlowPixelSize = PositiveEnvFloat("BUSDRIVER_LAMP_GLOW_SIZE", DefaultGlowPixelSize);

    /// <summary>光晕开关：默认开；<c>BUSDRIVER_LAMP_GLOW=0</c> 关闭（只留真实灯光）。</summary>
    static readonly bool GlowEnabled = !string.Equals(
        System.Environment.GetEnvironmentVariable("BUSDRIVER_LAMP_GLOW"), "0", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 光晕是否参与深度测试。默认**测试**（否则远处/建筑背后的灯头光晕会穿过建筑，整屏叠加成
    /// 一片黄雾）；为了不让灯头壳体把光晕核心裁成"甜甜圈"，光晕位置沿 +Y 抬起
    /// <see cref="GlowHeadOffsetY"/> 米，刚好露出灯头盒。阴影/穿墙 A/B 用
    /// <c>BUSDRIVER_LAMP_GLOW_DEPTH=0</c> 关闭深度测试。
    /// </summary>
    static readonly bool GlowDepthTest =
        !string.Equals(System.Environment.GetEnvironmentVariable("BUSDRIVER_LAMP_GLOW_DEPTH"), "0",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>光晕在 locator 位置基础上沿 +Y 抬起的米数（躲开灯头壳体，避免深度测试裁核心）。</summary>
    static readonly float GlowHeadOffsetY = EnvFloat("BUSDRIVER_LAMP_GLOW_OFFSET_Y", 0.35f);

    /// <summary>
    /// 光晕可见距离。FixedSize 的光晕不会随距离缩小，远处留在屏幕上的固定像素光晕会迅速堆成
    /// 大量过绘制；250 m 之外淡出（与 sign 的 short 剔除距离同一量级）。真实灯光本身有
    /// 90/120 m 的距离淡出，不受这里影响。
    /// </summary>
    const float GlowVisibilityEnd = 140f;

    /// <summary>淡出带宽：250 m 前 40 m 开始淡，避免远处光晕突然消失/出现。</summary>
    const float GlowVisibilityMargin = 40f;

    /// <summary>
    /// locator 名字优先级：先按精确匹配排序（<c>flare.lamp</c> 优先于 <c>flare.lamp.small</c>，
    /// 避免前缀误匹配），同优先级按 PMG locator 表顺序。所有命中的 locator 都会保留（不是只取
    /// 第一个）：lamp1/4/7/9 的两个同名 locator（左右灯头，±X）会各得到一盏灯/一个光晕。
    /// </summary>
    static readonly string[] FlareLocatorPriority = {
        "flare.lamp",
        "flare.lamp.small",
        "flare.lamp_pair",
        "flare.lamp_red",
    };

    /// <summary>每个灯模型的 locator 集合缓存：2000+ 实例共享 lamp1..9，不能逐实例重读 PMD。</summary>
    static readonly Dictionary<string, LampLocatorSet> LampLocatorCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>flare 模型 → 图集条带/纹理缓存（4 个 lamp_flare 模型，各一次）。</summary>
    static readonly Dictionary<string, FlareTemplate> FlareTemplates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>同一问题只告警一次：坏模型/缺 locator 会在上千个实例上重复出现。</summary>
    static readonly HashSet<string> WarnedKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>所有光晕共用的加法发光材质（Region 在网格 UV 里，材质只依赖图集，避免逐灯建材质）。</summary>
    static StandardMaterial3D? _flareMaterial;

    /// <summary>路灯是否开启，直接读 <see cref="MaterialGlobals.LampsOn"/>（由 sun 预设决定）。</summary>
    public static bool LampsOn => MaterialGlobals.LampsOn;

    /// <summary>
    /// 给一个已挂好模型的 sign holder 添加路灯灯光与光晕。仅当 <see cref="LampsOn"/> 且
    /// <paramref name="modelPath"/> 是路灯模型时创建；<b>每个 flare locator 一盏灯 + 一个光晕</b>，
    /// 节点名分别为 <c>LampLight_{index}</c> / <c>LampFlare_{index}</c>（index 为按优先级排序后的
    /// locator 序号，0 起；旧版固定名 <c>LampLight</c>/<c>LampFlare</c> 视为 index 0）。
    /// 重复调用会复用并更新已有节点（幂等），locator 变少时按前缀清理多余节点；最后给 holder
    /// 打 <see cref="LitMetaKey"/>=1 标记。
    ///
    /// <para><b>灯位与能量</b>：按 <see cref="FlareLocatorPriority"/> 排序后的全部 locator 各放
    /// 一盏灯，位置 = locator 位置（模型局部空间 = holder 局部空间），光程仍按各自 locator.y
    /// 计算。<see cref="LampEnergy"/> 是每根灯杆的总能量，按 locator 数均分（双臂各 4.5），
    /// 避免双臂灯比单臂灯亮一倍；没有 locator 或解析失败时才回退到模型局部 AABB 的
    /// <c>(center.x, max.y - 0.2, center.z)</c> 放 1 盏满能量灯。</para>
    ///
    /// <para><b>光晕</b>：只有找到 locator 且它映射到已知的 lamp flare 模型时才创建（没有原始
    /// 挂点就不猜位置）；材质/开关见 <c>BUSDRIVER_LAMP_GLOW*</c>。</para>
    /// </summary>
    /// <param name="holder">sign 实例的根节点（<see cref="SignSpawner"/> 里是 Node3D 或 RigidBody3D）。</param>
    /// <param name="modelPath">sign.def 里的模型路径，如 <c>/model/lamp/lamp5.pmd</c>。</param>
    public static void AttachToSign(Node3D holder, string modelPath) {
        if (holder == null || !LampsOn || !IsLampModel(modelPath)) {
            return;
        }

        LampLocatorSet locatorSet = ResolveLampLocators(modelPath);
        List<LampLocator> locators = locatorSet.Items;
        int lightCount = locators.Count > 0 ? locators.Count : 1;
        // 能量按灯头数均分：LampEnergy 是每根灯杆的总能量，双臂灯两个灯头各一半。
        float energyPerLight = LampEnergy / lightCount;

        // 幂等：按名字里的序号就地复用已有灯光；重复 AttachToSign 不会重复 AddChild。
        Dictionary<int, OmniLight3D> existingLights =
            CollectIndexedChildren<OmniLight3D>(holder, LightNodePrefix, LightNodeName);
        var keptLights = new HashSet<ulong>();
        if (locators.Count > 0) {
            for (int i = 0; i < locators.Count; i++) {
                LampLocator locator = locators[i];
                keptLights.Add(ApplyLight(
                    holder, existingLights, i, locator.Position, energyPerLight,
                    RangeForHeight(locator.Position.Y)).GetInstanceId());
            }
        } else {
            // 回退：模型没有 flare locator（或读取失败）时，沿用旧版一盏灯放在 AABB 顶端。
            Vector3 headPosition = FallbackHeadPosition;
            float headHeight = 0f;
            if (ComputeLocalBounds(holder) is { } bounds && IsUsable(bounds)) {
                Vector3 center = bounds.GetCenter();
                headHeight = bounds.Size.Y;
                headPosition = new Vector3(center.X, bounds.End.Y - HeadDrop, center.Z);
            }
            keptLights.Add(ApplyLight(
                holder, existingLights, 0, headPosition, energyPerLight,
                RangeForHeight(headHeight)).GetInstanceId());
        }
        RemoveStaleIndexedChildren<OmniLight3D>(holder, LightNodePrefix, LightNodeName, keptLights);

        if (GlowEnabled) {
            Dictionary<int, Sprite3D> existingFlares =
                CollectIndexedChildren<Sprite3D>(holder, FlareNodePrefix, FlareNodeName);
            var keptFlares = new HashSet<ulong>();
            for (int i = 0; i < locators.Count; i++) {
                LampLocator locator = locators[i];
                if (locator.FlareModelPath.Length == 0) {
                    continue;
                }
                Sprite3D? flare = ApplyFlare(
                    holder, existingFlares.GetValueOrDefault(i), i, locator.Position, locator.FlareModelPath);
                if (flare != null) {
                    keptFlares.Add(flare.GetInstanceId());
                }
            }
            RemoveStaleIndexedChildren<Sprite3D>(holder, FlareNodePrefix, FlareNodeName, keptFlares);
        }

        holder.SetMeta(LitMetaKey, 1);
    }

    /// <summary>
    /// 创建或更新一个路灯灯光节点（<c>LampLight_{index}</c>）。已有节点原地更新位置/能量/光程/
    /// 阴影/衰减，避免重复 AddChild；旧版固定名 <c>LampLight</c> 会被改名为 index 0 的新名字。
    /// </summary>
    static OmniLight3D ApplyLight(
        Node3D holder,
        Dictionary<int, OmniLight3D> existing,
        int index,
        Vector3 position,
        float energy,
        float range) {
        string nodeName = LightNodePrefix + index;
        if (!existing.TryGetValue(index, out OmniLight3D? light)) {
            light = new OmniLight3D {
                Name = nodeName,
                LightColor = LampColor,
                ShadowEnabled = ShadowsEnabled,
                // 90 m 起淡出、120 m 完全剔除：512 m 加载半径里的路灯可能有数百盏，
                // 距离淡出 + 关阴影是让 forward+/cluster 灯光预算不被路灯吃满的主要手段。
                DistanceFadeEnabled = true,
                DistanceFadeBegin = 90f,
                DistanceFadeLength = 120f,
            };
            holder.AddChild(light);
        } else if (!string.Equals(light.Name.ToString(), nodeName, StringComparison.Ordinal)) {
            light.Name = nodeName;
        }

        light.Position = position;
        light.LightColor = LampColor;
        light.LightEnergy = energy;
        light.OmniRange = range;
        light.OmniAttenuation = LampAttenuation;
        light.ShadowEnabled = ShadowsEnabled;
        return light;
    }

    /// <summary>
    /// 收集 holder 下符合本类命名规则的节点：<c>{prefix}{index}</c>，或旧版固定名（视为 index 0）。
    /// 同一 index 出现多个时保留先遇到的，其余会在 <see cref="RemoveStaleIndexedChildren{T}"/> 里清掉。
    /// </summary>
    static Dictionary<int, T> CollectIndexedChildren<T>(Node holder, string prefix, string legacyName)
        where T : Node {
        var result = new Dictionary<int, T>();
        foreach (Node child in holder.GetChildren()) {
            if (child is not T typed) {
                continue;
            }
            if (!TryParseIndexedName(typed.Name.ToString(), prefix, legacyName, out int index)) {
                continue;
            }
            result.TryAdd(index, typed);
        }
        return result;
    }

    /// <summary>
    /// 清理本类创建但本次不再需要的节点（locator 变少、重复项等）。只处理带本类前缀或旧版固定名
    /// 的节点，不会碰模型、贴花、碰撞体等其它子节点。
    /// </summary>
    static void RemoveStaleIndexedChildren<T>(
        Node holder, string prefix, string legacyName, HashSet<ulong> keepIds) where T : Node {
        foreach (Node child in holder.GetChildren()) {
            if (child is not T typed) {
                continue;
            }
            string name = typed.Name.ToString();
            bool ours = name.StartsWith(prefix, StringComparison.Ordinal)
                        || string.Equals(name, legacyName, StringComparison.Ordinal);
            if (!ours || keepIds.Contains(typed.GetInstanceId())) {
                continue;
            }
            holder.RemoveChild(typed);
            typed.Free();
        }
    }

    /// <summary>解析本类节点名：旧版固定名视为序号 0；否则要求 <c>{prefix}{非负整数}</c>。</summary>
    static bool TryParseIndexedName(string name, string prefix, string legacyName, out int index) {
        if (string.Equals(name, legacyName, StringComparison.Ordinal)) {
            index = 0;
            return true;
        }
        if (name.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(
                name[prefix.Length..],
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out index)
            && index >= 0) {
            return true;
        }
        index = -1;
        return false;
    }

    /// <summary>灯高 → 光程：clamp(灯高 × 系数, 8, 45)。灯高为 0（无 locator 且 bounds 无效）时取 8 m。</summary>
    static float RangeForHeight(float headHeight) =>
        Mathf.Clamp(headHeight * RangePerModelHeight, MinRange, MaxRange);

    /// <summary>
    /// 是否为路灯模型：<c>sign.def</c> 里的 <c>/model/lamp/lamp1..9.pmd</c>。主判据是目录
    /// <c>/model/lamp/</c>；额外接受文件名 <c>lamp*.pmd</c>（不含目录的松散路径，或以后挪到
    /// 其它目录的路灯模型），避免只靠硬编码的 9 个路径。
    /// </summary>
    public static bool IsLampModel(string modelPath) {
        if (string.IsNullOrWhiteSpace(modelPath)) {
            return false;
        }

        string path = modelPath.Trim().Replace('\\', '/');
        if (path.Contains("/model/lamp/", StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        int slash = path.LastIndexOf('/');
        string file = slash >= 0 ? path[(slash + 1)..] : path;
        return file.StartsWith("lamp", StringComparison.OrdinalIgnoreCase)
               && file.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------
    // locator：原版 flare 挂点
    // ---------------------------------------------------------------------

    /// <summary>一个 flare locator 的解析结果：灯位 + 原始名 + 对应的原版 flare 模型。</summary>
    sealed class LampLocator {
        /// <summary>holder 局部空间（模型局部空间）的灯位。</summary>
        public Vector3 Position;

        /// <summary>原始 locator 名（如 <c>flare.lamp_pair</c>），调试日志用。</summary>
        public string Name = "";

        /// <summary>对应的原版 flare 模型路径；locator 名不在映射表里时为空（仍保留真实灯光）。</summary>
        public string FlareModelPath = "";
    }

    /// <summary>一个路灯模型的全部 flare locator（已排序；解析失败也缓存，避免对上千实例反复重试/告警）。</summary>
    sealed class LampLocatorSet {
        /// <summary>按 <see cref="FlareLocatorPriority"/> 排序、同优先级按 PMG 表顺序；元素序号即节点序号。</summary>
        public readonly List<LampLocator> Items = new();

        public bool Found => Items.Count > 0;
    }

    /// <summary>
    /// 解析路灯模型的全部 flare locator（结果缓存）。<c>PmdFile</c> 内部通过 VFS 读取 PMD 及其 PMG，
    /// locator 表在 PMG 里；名字来自 PMG 的 name block（<see cref="PmgFile.Locator.Name"/> 是完整名）。
    /// 命中的 locator 按 <see cref="FlareLocatorPriority"/> 排序，同优先级保持 PMG 表顺序，
    /// 确保双臂灯 0/1 序号与模型左右灯头（+X 在前）一致。
    /// </summary>
    static LampLocatorSet ResolveLampLocators(string modelPath) {
        if (LampLocatorCache.TryGetValue(modelPath, out LampLocatorSet? cached)) {
            return cached;
        }

        var result = new LampLocatorSet();
        try {
            var pmd = new PmdFile(GamePaths.NormalizeRelativePath(modelPath));
            PmgFile pmg = pmd.pmgFile;
            if (pmg?.locators != null) {
                var candidates = new List<(PmgFile.Locator Locator, int Rank, int Order)>();
                for (int i = 0; i < pmg.locators.Length; i++) {
                    PmgFile.Locator? locator = pmg.locators[i];
                    if (locator == null || string.IsNullOrEmpty(locator.Name)) {
                        continue;
                    }
                    if (locator.Name.IndexOf("flare", StringComparison.OrdinalIgnoreCase) < 0) {
                        continue;
                    }
                    candidates.Add((locator, FlareLocatorRank(locator.Name), i));
                }

                // List.Sort 不稳定，所以把 PMG 表序也作为比较键：同名 locator 的先后关系可复现。
                candidates.Sort(static (a, b) => {
                    int byRank = a.Rank.CompareTo(b.Rank);
                    return byRank != 0 ? byRank : a.Order.CompareTo(b.Order);
                });
                foreach (var candidate in candidates) {
                    result.Items.Add(new LampLocator {
                        Name = candidate.Locator.Name,
                        Position = new Vector3(
                            candidate.Locator.position.x,
                            candidate.Locator.position.y,
                            candidate.Locator.position.z),
                        FlareModelPath = FlareModelFor(candidate.Locator.Name) ?? "",
                    });
                }
            }

            if (!result.Found) {
                WarnOnce($"locator:{modelPath}",
                    $"[lamp] {modelPath} 没有名字含 'flare' 的 locator，灯位回退模型 AABB 顶端");
            }
        } catch (Exception e) {
            WarnOnce($"locator-error:{modelPath}",
                $"[lamp] {modelPath} locator 读取失败（{e.Message}），灯位回退模型 AABB 顶端");
        }

        LampLocatorCache[modelPath] = result;
        return result;
    }

    /// <summary>locator 名的优先级：精确匹配越靠前越小；其它含 flare 的名字排最后（同分按 PMG 表序）。</summary>
    static int FlareLocatorRank(string locatorName) {
        for (int i = 0; i < FlareLocatorPriority.Length; i++) {
            if (string.Equals(locatorName, FlareLocatorPriority[i], StringComparison.OrdinalIgnoreCase)) {
                return i;
            }
        }
        return FlareLocatorPriority.Length;
    }

    /// <summary>locator 名 → 原版 flare 模型（base 里实际存在的 4 个 lamp flare 模型；其它名字忽略）。</summary>
    static string? FlareModelFor(string locatorName) {
        if (string.Equals(locatorName, "flare.lamp", StringComparison.OrdinalIgnoreCase)) {
            return "/model/flare/lamp_flare.pmd";
        }
        if (string.Equals(locatorName, "flare.lamp.small", StringComparison.OrdinalIgnoreCase)) {
            return "/model/flare/lamp_flare_small.pmd";
        }
        if (string.Equals(locatorName, "flare.lamp_pair", StringComparison.OrdinalIgnoreCase)) {
            return "/model/flare/lamp_flare_pair.pmd";
        }
        if (string.Equals(locatorName, "flare.lamp_red", StringComparison.OrdinalIgnoreCase)) {
            return "/model/flare/lamp_flare_red.pmd";
        }
        return null;
    }

    // ---------------------------------------------------------------------
    // Sprite3D 光晕：图集条带 + 屏幕像素大小 + 加法混合
    // ---------------------------------------------------------------------

    /// <summary>一个 flare 模型对应的图集信息：整张图集纹理 + 该模型 UV 覆盖的像素条带。</summary>
    sealed class FlareTemplate {
        public Texture2D? Atlas;

        /// <summary>图集内的像素区域（<see cref="Sprite3D.RegionRect"/> 用）。</summary>
        public Rect2 Region;

        /// <summary>条带宽/高，用来把 Sprite3D 的条带面片拉回原版的正方形。</summary>
        public float Aspect = 1f;
    }

    /// <summary>
    /// 创建或更新 holder 在某个 locator 位置的光晕 Sprite3D（<c>LampFlare_{index}</c>）。图集纹理
    /// 按需加载/缓存；材质全局共用一个，避免每个灯头一份材质。已有节点原地更新（位置/图集条带/
    /// 缩放），不重复 AddChild。失败（图集缺失等）只告警一次并返回 <c>null</c>，真实灯光不受影响。
    /// </summary>
    static Sprite3D? ApplyFlare(
        Node3D holder, Sprite3D? flare, int index, Vector3 position, string flareModelPath) {
        FlareTemplate template = GetFlareTemplate(flareModelPath);
        Texture2D? atlas = template.Atlas;
        if (atlas == null || template.Region.Size.X <= 0f || template.Region.Size.Y <= 0f) {
            return null;
        }

        bool created = flare == null;
        if (created) {
            flare = new Sprite3D();
        }
        Sprite3D sprite = flare!;
        sprite.Name = FlareNodePrefix + index;
        sprite.Position = position + new Vector3(0f, GlowHeadOffsetY, 0f);
        sprite.Texture = atlas;
        // 图集是"竖着排的条带"：RegionRect 用像素坐标圈出本模型的那一条。
        sprite.RegionEnabled = true;
        sprite.RegionRect = template.Region;
        sprite.PixelSize = GlowPixelSize;
        sprite.Centered = true;
        sprite.Billboard = BaseMaterial3D.BillboardModeEnum.Enabled;
        sprite.Shaded = false;
        sprite.Transparent = true;
        sprite.FixedSize = true;
        sprite.NoDepthTest = !GlowDepthTest;
        sprite.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        // FixedSize 光晕不随距离缩小：远处必须淡出，否则整屏过绘制。
        sprite.VisibilityRangeEnd = GlowVisibilityEnd;
        sprite.VisibilityRangeEndMargin = GlowVisibilityMargin;
        sprite.VisibilityRangeFadeMode = GeometryInstance3D.VisibilityRangeFadeModeEnum.Self;
        // 条带是 2:1，而原版 flare 面片是正方形：Y 按 宽/高 拉回（材质开 BillboardKeepScale 保留缩放）。
        sprite.Scale = new Vector3(1f, template.Aspect, 1f);
        sprite.MaterialOverride = GetFlareMaterial(atlas);
        if (created) {
            holder.AddChild(sprite);
        }
        return sprite;
    }

    /// <summary>
    /// 所有光晕共用的材质：无光照 + alpha 透明 + 加法混合，并把 billboard / 固定屏幕大小 /
    /// 保留节点缩放都放在材质里（MaterialOverride 会替换 Sprite3D 自带的内部材质，所以这些
    /// 渲染特性必须在这里再声明一次）。颜色用暖白，图集 alpha 控制光晕边缘。
    /// </summary>
    static StandardMaterial3D GetFlareMaterial(Texture2D atlas) {
        if (_flareMaterial != null) {
            return _flareMaterial;
        }

        _flareMaterial = new StandardMaterial3D {
            AlbedoTexture = atlas,
            AlbedoColor = FlareColor,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Enabled,
            BillboardKeepScale = true,
            FixedSize = true,
            NoDepthTest = !GlowDepthTest,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            // 光晕总是被放大（约 400 px 显示 256 px 条带），不需要 mipmap；用 Linear 还能避免
            // 高 mip 级别把相邻色带（红/绿信号灯）混进路灯条带边缘。
            TextureFilter = BaseMaterial3D.TextureFilterEnum.Linear,
        };
        return _flareMaterial;
    }

    /// <summary>
    /// 加载/缓存 flare 图集 + 图集条带。条带由 flare 模型自身的 PMG UV 反推（含 V 轴换算），
    /// 这样 lamp_flare / lamp_flare_small / lamp_flare_pair / lamp_flare_red 各取各的条带；
    /// UV 读取失败时退回 lamp_flare 的固定条带（底部 0.25 带），并只告警一次。
    /// </summary>
    static FlareTemplate GetFlareTemplate(string flareModelPath) {
        if (FlareTemplates.TryGetValue(flareModelPath, out FlareTemplate? cached)) {
            return cached;
        }

        var template = new FlareTemplate();
        try {
            var atlasFile = new DdsFile(FlareAtlasPath);
            template.Atlas = DdsTextureFactory.CreateTexture(atlasFile.Image, FlareAtlasPath);
        } catch (Exception e) {
            WarnOnce($"flare-atlas:{flareModelPath}",
                $"[lamp] flare 图集 {FlareAtlasPath} 加载失败（{e.Message}），跳过光晕");
        }

        if (template.Atlas != null) {
            float width = template.Atlas.GetWidth();
            float height = template.Atlas.GetHeight();
            Rect2? uv = ReadFlareUvRect(flareModelPath);
            if (uv is { } rect && rect.Size.X > 0f && rect.Size.Y > 0f) {
                // PMG UV（V=0 在纹理底部）→ Godot 纹理像素（V=0 在顶部）：y = (1 - v) * H。
                float x0 = Mathf.Clamp(rect.Position.X, 0f, 1f) * width;
                float x1 = Mathf.Clamp(rect.Position.X + rect.Size.X, 0f, 1f) * width;
                float y0 = (1f - Mathf.Clamp(rect.Position.Y + rect.Size.Y, 0f, 1f)) * height;
                float y1 = (1f - Mathf.Clamp(rect.Position.Y, 0f, 1f)) * height;
                template.Region = new Rect2(
                    x0, y0, Mathf.Max(1f, x1 - x0), Mathf.Max(1f, y1 - y0));
            } else {
                // 兜底：lamp_flare* 的 UV 都是 V 0..0.25，按上面的换算落在纹理底部四分之一。
                template.Region = new Rect2(0f, height * 0.75f, width, height * 0.25f);
                WarnOnce($"flare-uv-fallback:{flareModelPath}",
                    $"[lamp] flare 模型 {flareModelPath} 的 UV 不可用，光晕退回图集底部 0.25 带");
            }

            if (template.Region.Size.Y > 0f) {
                template.Aspect = template.Region.Size.X / template.Region.Size.Y;
            }
        }

        FlareTemplates[flareModelPath] = template;
        return template;
    }

    /// <summary>
    /// 读取一个 flare 模型 PMG 的 UV 包围盒（模型空间 UV，未做 V 轴换算）。多个 mesh 合并取
    /// 最小/最大；没有 UV 返回 <c>null</c>。只读 PMG（不建网格），4 个模型各一次。
    /// </summary>
    static Rect2? ReadFlareUvRect(string flareModelPath) {
        try {
            string normalized = GamePaths.NormalizeRelativePath(flareModelPath);
            string pmgPath = normalized.Replace(".pmd", ".pmg", StringComparison.OrdinalIgnoreCase);
            var pmg = new PmgFile(pmgPath);
            if (pmg.meshes == null) {
                return null;
            }

            float u0 = float.MaxValue;
            float u1 = float.MinValue;
            float v0 = float.MaxValue;
            float v1 = float.MinValue;
            bool any = false;
            foreach (PmgFile.Mesh mesh in pmg.meshes) {
                if (mesh?.uv == null) {
                    continue;
                }
                foreach (Vec2 uv in mesh.uv) {
                    u0 = Math.Min(u0, uv.x);
                    u1 = Math.Max(u1, uv.x);
                    v0 = Math.Min(v0, uv.y);
                    v1 = Math.Max(v1, uv.y);
                    any = true;
                }
            }

            return any ? new Rect2(u0, v0, u1 - u0, v1 - v0) : null;
        } catch (Exception e) {
            WarnOnce($"flare-uv-error:{flareModelPath}",
                $"[lamp] flare 模型 {flareModelPath} 的 UV 读取失败（{e.Message}），光晕使用兜底条带");
            return null;
        }
    }

    /// <summary>同一问题只告警一次；键区分模型/原因，避免同一个坏模型在两千个实例上刷屏。</summary>
    static void WarnOnce(string key, string message) {
        if (!WarnedKeys.Add(key)) {
            return;
        }
        CoreLog.Warn(message);
    }

    // ---------------------------------------------------------------------
    // 通用工具
    // ---------------------------------------------------------------------

    /// <summary>环境变量浮点覆盖（InvariantCulture）；解析失败/非正数时用默认值。</summary>
    static float PositiveEnvFloat(string name, float fallback) {
        float value = EnvFloat(name, fallback);
        return value > 0f ? value : fallback;
    }

    static float EnvFloat(string name, float fallback) {
        return float.TryParse(System.Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float parsed)
            ? parsed
            : fallback;
    }

    /// <summary>
    /// 合并 <paramref name="root"/> 子树里所有 <see cref="MeshInstance3D"/> 的 AABB，返回
    /// <b>root 局部空间</b>的包围盒（root 自身 transform 不计入）；子树里没有网格返回 <c>null</c>。
    ///
    /// <para><b>语义稳定约定</b>：车辆灯光模块会复用本函数（用模型局部 AABB 顶端放车灯光源），
    /// 因此这里是纯几何函数——不依赖节点是否已进入场景树（sign holder 在挂灯时还没 AddChild），
    /// 所以自己沿父链组合 <see cref="Node3D.Transform"/>，不用 <c>GlobalTransform</c>。
    /// 空网格（<c>Mesh == null</c>）和零尺寸 AABB 会被跳过，不参与合并。</para>
    /// </summary>
    public static Aabb? ComputeLocalBounds(Node3D root) {
        if (root == null) {
            return null;
        }

        Aabb? bounds = null;
        AccumulateMeshBounds(root, Transform3D.Identity, ref bounds);
        return bounds;
    }

    static void AccumulateMeshBounds(Node3D node, Transform3D nodeToRoot, ref Aabb? bounds) {
        if (node is MeshInstance3D meshInstance && meshInstance.Mesh != null) {
            Aabb local = meshInstance.GetAabb();
            // 空/零尺寸网格（PMG 里的占位 mesh）会把包围盒拉到节点原点，直接跳过。
            if (local.Size.LengthSquared() > 0f) {
                Aabb transformed = TransformAabb(local, nodeToRoot);
                bounds = bounds is { } current ? current.Merge(transformed) : transformed;
            }
        }

        foreach (Node child in node.GetChildren()) {
            if (child is Node3D child3D) {
                AccumulateMeshBounds(child3D, nodeToRoot * child3D.Transform, ref bounds);
            }
        }
    }

    /// <summary>把局部 AABB 的 8 个角变换后重新包成轴对齐盒（Godot 没有 AABB×Transform 的算子）。</summary>
    static Aabb TransformAabb(Aabb local, Transform3D transform) {
        Vector3 min = local.Position;
        Vector3 max = local.End;
        Aabb result = new(transform * min, Vector3.Zero);
        result = result.Expand(transform * new Vector3(max.X, min.Y, min.Z));
        result = result.Expand(transform * new Vector3(min.X, max.Y, min.Z));
        result = result.Expand(transform * new Vector3(max.X, max.Y, min.Z));
        result = result.Expand(transform * new Vector3(min.X, min.Y, max.Z));
        result = result.Expand(transform * new Vector3(max.X, min.Y, max.Z));
        result = result.Expand(transform * new Vector3(min.X, max.Y, max.Z));
        result = result.Expand(transform * max);
        return result;
    }

    /// <summary>三个轴都为 0 的 AABB 无法给出灯头高度/中心，视作无效。</summary>
    static bool IsUsable(Aabb bounds) => bounds.Size.LengthSquared() > 0f;
}
