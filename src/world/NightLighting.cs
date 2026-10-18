using System;
using Godot;

namespace BusDriver.World;

/// <summary>
/// 路灯的"真实灯光"（夜景照明第一版：只加光源，不改材质、不动已有地面光斑）。
///
/// <para><b>数据来源</b>：<c>sun_data.def</c> 的 <c>lamps</c> 列是原版的开灯预设，已由
/// <c>EnvironmentLighting</c> 写进 <see cref="MaterialGlobals.LampsOn"/>（调试可用
/// <c>BUSDRIVER_LAMPS=1/0</c> 强制开/关）。路灯本体不是独立对象，而是走 sign 系统生成：
/// <c>base/def/world/sign.def</c> 的 sign0/sign6..13 指向 <c>/model/lamp/lamp1..9.pmd</c>，
/// 由 <see cref="SignSpawner"/> 的 <c>RoadSideSigns</c>（每条道路左右侧的
/// <c>modelNum/modelOffset/modelDistance</c> 重复行）与随机街具生成到道路 origin 上。</para>
///
/// <para><b>原版行为</b>：路灯的"亮"主要来自灯下加色贴花（<c>sign.def</c> 的 decal 列，
/// 移植版见 <c>SignSpawner.AddLampDecal</c>）与夜间自发光材质——即一张烘焙好的地面光池，
/// 不会照亮灯杆/车身。移植版在此基础上补一盏真实 <see cref="OmniLight3D"/>，让路面、灯杆和
/// 车身在 <c>sun8 city_night</c> 这类无直射光的预设下获得真实的距离衰减（阴影默认关），
/// 以解决"夜景整体过暗"。</para>
///
/// <para><b>挂接点</b>：<see cref="SignSpawner"/> 在 <c>holder.AddChild(model)</c> 之后调用
/// <see cref="AttachToSign"/>，灯光挂在 sign 的 holder 上（用 holder 局部坐标）。因此灯光跟随
/// 道路 origin/chunk 流式加载卸载，也会跟着 <c>fall = true</c> 的路灯刚体一起被撞倒。</para>
///
/// <para><b>与光斑的关系</b>：本类只加光源，<see cref="SignSpawner.AddLampDecal"/> 的加法贴花
/// 保持原样；两者叠加会偏亮一份，是否调低贴花/能量留待夜景截图标定（见 docs）。</para>
/// </summary>
public static class NightLighting {
    /// <summary>灯光节点名。去重（<see cref="AttachToSign"/> 幂等）和调试找节点都靠它。</summary>
    public const string LightNodeName = "LampLight";

    /// <summary>holder 上的元数据标记：1 = 这盏路灯已经点亮（含灯光节点已存在的情况）。</summary>
    public const string LitMetaKey = "lamp_lit";

    /// <summary>灯头位置在模型 AABB 顶端下方多少米（灯罩不是无限薄，往下 0.2 m 落在灯头内）。</summary>
    const float HeadDrop = 0.2f;

    /// <summary>暖白路灯色（约 3700K），与 <c>lampN</c> 贴花的暖色光池一致。</summary>
    static readonly Color LampColor = new(1.0f, 0.84f, 0.62f);

    /// <summary>
    /// 灯光能量。lamp1..9 实测灯头高 15–20 m（lamp3 例外 5.6 m），2.0 时灯下路面照度仅 ~0.09，
    /// 夜景截图标定后提到 9.0；可用 <c>BUSDRIVER_LAMP_ENERGY</c> 覆盖做 A/B。
    /// </summary>
    static readonly float LampEnergy = EnvFloat("BUSDRIVER_LAMP_ENERGY", 9f);

    /// <summary>光程 = 模型高度 × 该系数（高杆灯照得更远，矮的庭院灯照得近）。</summary>
    static readonly float RangePerModelHeight = EnvFloat("BUSDRIVER_LAMP_RANGE_SCALE", 2.4f);

    /// <summary>光程下限：模型很小/无网格时仍要照亮灯下路面。</summary>
    const float MinRange = 8f;

    /// <summary>光程上限：避免单个高杆灯把整个 cluster 的灯光预算吃掉。</summary>
    static readonly float MaxRange = EnvFloat("BUSDRIVER_LAMP_RANGE_MAX", 45f);

    /// <summary>距离衰减指数（Godot omni_attenuation）：标定用，默认保持 1.0。</summary>
    static readonly float LampAttenuation = EnvFloat("BUSDRIVER_LAMP_ATTENUATION", 1.0f);

    static float EnvFloat(string name, float fallback) {
        return float.TryParse(System.Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float parsed)
            ? parsed
            : fallback;
    }

    /// <summary>
    /// 阴影默认关。bus1 实测约 2332 个路侧实例（大部分是路灯），逐灯阴影在灯多时开销很大，
    /// 且路灯本身的高频阴影对夜景观感贡献有限；需要时用 <c>BUSDRIVER_LAMP_SHADOWS=1</c> 打开对比。
    /// </summary>
    static readonly bool ShadowsEnabled =
        System.Environment.GetEnvironmentVariable("BUSDRIVER_LAMP_SHADOWS") == "1";

    /// <summary>bounds 无效（模型没有网格）时的灯头位置：按常见 4 m 高路灯估算。</summary>
    static readonly Vector3 FallbackHeadPosition = new(0f, 4f, 0f);

    /// <summary>路灯是否开启，直接读 <see cref="MaterialGlobals.LampsOn"/>（由 sun 预设决定）。</summary>
    public static bool LampsOn => MaterialGlobals.LampsOn;

    /// <summary>
    /// 给一个已挂好模型的 sign holder 添加路灯灯光。仅当 <see cref="LampsOn"/> 且
    /// <paramref name="modelPath"/> 是路灯模型时创建；灯光节点固定名为
    /// <see cref="LightNodeName"/>，重复调用不会重复添加（幂等），并给 holder 打
    /// <see cref="LitMetaKey"/>=1 标记。
    ///
    /// <para><b>灯头位置</b>：取模型局部 AABB 的 <c>(center.x, max.y - 0.2, center.z)</c>。
    /// <c>lamp1..9</c> 的 PMD 在局部空间沿 +Y 立起，AABB 顶端就是灯臂/灯头所在高度；
    /// 横向取 AABB 中心是对灯臂外伸的近似（单臂灯的灯头其实偏向路侧，精确位置需要读灯头
    /// 网格/locator，属后续标定项）。bounds 无效时回退 <c>(0, 4, 0)</c>。</para>
    ///
    /// <para><b>位置坐标系</b>：holder 局部空间（holder 自己带道路上的位置/旋转），所以灯光
    /// 不需要等节点进入场景树，也不受 <c>AddChild</c> 顺序影响。</para>
    /// </summary>
    /// <param name="holder">sign 实例的根节点（<see cref="SignSpawner"/> 里是 Node3D 或 RigidBody3D）。</param>
    /// <param name="modelPath">sign.def 里的模型路径，如 <c>/model/lamp/lamp5.pmd</c>。</param>
    public static void AttachToSign(Node3D holder, string modelPath) {
        if (holder == null || !LampsOn || !IsLampModel(modelPath)) {
            return;
        }

        // 幂等：同一个 holder 重复生成/重载时只保留一盏灯（就地复用已有节点）。
        if (holder.GetNodeOrNull<OmniLight3D>(LightNodeName) != null) {
            holder.SetMeta(LitMetaKey, 1);
            return;
        }

        float modelHeight = 0f;
        Vector3 headPosition = FallbackHeadPosition;
        if (ComputeLocalBounds(holder) is { } bounds && IsUsable(bounds)) {
            Vector3 center = bounds.GetCenter();
            modelHeight = bounds.Size.Y;
            headPosition = new Vector3(center.X, bounds.End.Y - HeadDrop, center.Z);
        }

        var light = new OmniLight3D {
            Name = LightNodeName,
            Position = headPosition,
            LightColor = LampColor,
            LightEnergy = LampEnergy,
            OmniRange = Mathf.Clamp(modelHeight * RangePerModelHeight, MinRange, MaxRange),
            OmniAttenuation = LampAttenuation,
            ShadowEnabled = ShadowsEnabled,
            // 90 m 起淡出、120 m 完全剔除：512 m 加载半径里的路灯可能有数百盏，
            // 距离淡出 + 关阴影是让 forward+/cluster 灯光预算不被路灯吃满的主要手段。
            DistanceFadeEnabled = true,
            DistanceFadeBegin = 90f,
            DistanceFadeLength = 120f,
        };
        holder.AddChild(light);
        holder.SetMeta(LitMetaKey, 1);
    }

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
