using Godot;
using BusDriver.World;

namespace BusDriver.Vehicle;

/// <summary>
/// 玩家巴士车灯：把原版 <c>truck_light</c> 的前大灯近似成两盏 <see cref="SpotLight3D"/>，
/// 尾灯用两盏暗红 <see cref="OmniLight3D"/>。
///
/// <para><b>为什么这样近似</b>：原版 busdriver.exe 的 <c>truck_light</c> 是一组聚光参数
/// （颜色、能量、照射距离、锥角和距离衰减），渲染器用它对路面做逐像素聚光。Godot 的
/// <see cref="SpotLight3D"/> 语义接近（沿节点 -Z 发射、锥角、range、能量和距离淡出），
/// 因此直接映射；不生成可见光柱 mesh，避免夜景里出现原版没有的体积光。</para>
///
/// <para><b>开关</b>：<c>sun_data.def</c> 的 <c>lamps</c> 列由 <c>EnvironmentLighting</c> 写进
/// <see cref="MaterialGlobals.LampsOn"/>；<c>BUSDRIVER_HEADLIGHTS=1/0</c> 可覆盖（夜景 A/B 调试）。
/// 灯光节点始终创建，只切换可见性和能量，便于运行期调用 <see cref="SetEnabled"/>。</para>
///
/// <para><b>坐标系</b>：车辆局部 +Z=前、+X=右、+Y=上；灯光节点直接挂在
/// <see cref="VehicleController"/> 下（不挂在 <c>VisualBody</c>，避免车身动画/网格变换带动灯光）。
/// <c>VisualBody</c> 根部自身带 Y π 修正（见 <c>VehicleModelGeometry.LoadVisual</c>），而
/// <see cref="NightLighting.ComputeLocalBounds"/> 返回的是 root 局部空间（不含 root 自身 transform），
/// 所以这里把包围盒 8 个角经 <c>visualBody.Transform</c> 变换到车辆局部空间后再取 AABB。</para>
/// </summary>
public static class VehicleLights {
    /// <summary>车灯节点名。去重和 <see cref="SetEnabled"/> 查找都靠它。</summary>
    public const string RootNodeName = "VehicleLights";

    /// <summary>前大灯能量（Godot 4 LightEnergy）；原版 truck_light 的近似值，待夜景截图标定。</summary>
    const float HeadlightEnergy = 4.0f;

    /// <summary>尾灯能量：夜间常暗的示廓灯，尚未接刹车增亮。</summary>
    const float TaillightEnergy = 0.5f;

    /// <summary>前大灯下俯角（弧度），约 4.5°。</summary>
    const float HeadlightPitch = 0.0785f;

    /// <summary>灯光节点上缓存原始能量，<see cref="SetEnabled"/> 关灯归零后可恢复。</summary>
    const string BaseEnergyMeta = "vehicle_light_energy";

    /// <summary>无 VisualBody / 无可用网格时的兜底 AABB（车辆局部空间，约 12 m 长的巴士）。</summary>
    static readonly Aabb FallbackBounds = new(new Vector3(-1.2f, 0f, -6f), new Vector3(2.4f, 3f, 12f));

    /// <summary>
    /// 给一辆已加载完 VisualBody 的车辆挂车灯。幂等：已有 <see cref="RootNodeName"/> 时直接返回。
    /// 世界/场景里是否真正点亮由 <see cref="MaterialGlobals.LampsOn"/>（及调试覆盖）决定。
    /// </summary>
    public static void Attach(VehicleController vehicle) {
        if (vehicle == null) {
            return;
        }

        if (vehicle.GetNodeOrNull(RootNodeName) != null) {
            return;
        }

        Node3D visualBody = vehicle.GetNodeOrNull<Node3D>("VisualBody");
        Aabb bounds = ResolveVehicleBounds(visualBody);

        // 车灯根节点挂在车辆刚体上，而不是 VisualBody：车身网格的局部变换/动画不会拖动灯光。
        var lightsRoot = new Node3D { Name = RootNodeName };
        vehicle.AddChild(lightsRoot);

        // 前大灯：车头包围盒前沿内侧 0.15 m、车身高度的 22%，左右各 32% 车宽。
        float headX = bounds.Size.X * 0.32f;
        float headY = bounds.Position.Y + bounds.Size.Y * 0.22f;
        float headZ = bounds.End.Z - 0.15f;
        Basis headBasis = BuildHeadlightBasis();

        // 方向自检：SpotLight3D 沿节点 -Z 发射，经 Basis 后应指向车辆 +Z 且略向下。
        // 正常不会触发；若 Godot 旋转符号约定变了，日志里会留下明显告警。
        Vector3 beam = headBasis * Vector3.Forward;
        if (beam.Z <= 0f || beam.Y >= 0f) {
            VehicleLoadLog.Warn($"VehicleLights: 前大灯朝向异常 beam=({beam.X:F2},{beam.Y:F2},{beam.Z:F2})");
        }

        AddHeadlight(lightsRoot, "Headlight_L", new Vector3(-headX, headY, headZ), headBasis);
        AddHeadlight(lightsRoot, "Headlight_R", new Vector3(headX, headY, headZ), headBasis);

        // 尾灯：车尾包围盒后沿内侧 0.15 m、车身高度的 55%，左右各 35% 车宽。
        float tailX = bounds.Size.X * 0.35f;
        float tailY = bounds.Position.Y + bounds.Size.Y * 0.55f;
        float tailZ = bounds.Position.Z + 0.15f;
        AddTaillight(lightsRoot, "Taillight_L", new Vector3(-tailX, tailY, tailZ));
        AddTaillight(lightsRoot, "Taillight_R", new Vector3(tailX, tailY, tailZ));

        bool lampsOn = ResolveLampsOn();
        SetEnabled(vehicle, lampsOn);

        VehicleLoadLog.Section("Vehicle lights");
        VehicleLoadLog.Info(
            $"bounds(vehicle local): pos=({bounds.Position.X:F2},{bounds.Position.Y:F2},{bounds.Position.Z:F2}) " +
            $"size=({bounds.Size.X:F2},{bounds.Size.Y:F2},{bounds.Size.Z:F2})");
        VehicleLoadLog.Info(
            $"headlights z={headZ:F2} y={headY:F2} x=±{headX:F2} beam=({beam.X:F2},{beam.Y:F2},{beam.Z:F2}); " +
            $"taillights z={tailZ:F2} y={tailY:F2} x=±{tailX:F2}; " +
            $"enabled={lampsOn} (LampsOn={MaterialGlobals.LampsOn})");
    }

    /// <summary>
    /// 开/关一辆车上的全部车灯：按 <see cref="RootNodeName"/> 找根节点，递归处理所有 <see cref="Light3D"/>。
    ///
    /// <para>Godot 4 的 <see cref="Light3D"/> 没有 <c>Enabled</c> 属性；可靠做法是把
    /// <see cref="Node3D.Visible"/> 置 false（整盏灯退出渲染/光照收集），同时把 <c>LightEnergy</c>
    /// 归零并缓存原值，避免隐藏的灯仍被灯光预算统计。重新打开时恢复原始能量。</para>
    /// </summary>
    public static void SetEnabled(Node3D vehicle, bool on) {
        if (vehicle == null) {
            return;
        }

        Node lightsRoot = vehicle.GetNodeOrNull(RootNodeName);
        if (lightsRoot == null) {
            return;
        }

        SetEnabledRecursive(lightsRoot, on);
    }

    static void SetEnabledRecursive(Node node, bool on) {
        foreach (Node child in node.GetChildren()) {
            if (child is Light3D light) {
                if (!light.HasMeta(BaseEnergyMeta)) {
                    light.SetMeta(BaseEnergyMeta, light.LightEnergy);
                }
                float baseEnergy = light.GetMeta(BaseEnergyMeta).AsSingle();
                light.Visible = on;
                light.LightEnergy = on ? baseEnergy : 0f;
            }
            SetEnabledRecursive(child, on);
        }
    }

    /// <summary>
    /// 解析车辆局部 AABB。<see cref="NightLighting.ComputeLocalBounds"/> 返回 VisualBody
    /// 自身局部空间（root transform 不计入），而 VisualBody 根部带 Y π 修正；直接拿它当车辆空间
    /// 会把车头/车尾对调，所以先用 <c>visualBody.Transform</c> 变换到车辆局部空间。
    /// </summary>
    static Aabb ResolveVehicleBounds(Node3D visualBody) {
        if (visualBody == null) {
            VehicleLoadLog.Warn("VehicleLights: VisualBody 缺失，使用兜底 AABB（车灯位置为估算）。");
            return FallbackBounds;
        }

        Aabb? local = NightLighting.ComputeLocalBounds(visualBody);
        if (local is not { } localBounds || localBounds.Size.LengthSquared() < 1e-6f) {
            VehicleLoadLog.Warn("VehicleLights: VisualBody 没有可用网格包围盒，使用兜底 AABB。");
            return FallbackBounds;
        }

        Aabb vehicleBounds = TransformAabb(localBounds, visualBody.Transform);
        if (vehicleBounds.Size.LengthSquared() < 1e-6f) {
            VehicleLoadLog.Warn("VehicleLights: VisualBody→车辆空间 AABB 无效，使用兜底 AABB。");
            return FallbackBounds;
        }

        return vehicleBounds;
    }

    /// <summary>
    /// 把局部 AABB 的 8 个角经 <paramref name="transform"/> 变换后重新包成轴对齐盒。
    /// Godot 没有 AABB × Transform 的算子，旋转（这里是 VisualBody 的 Y π）必须靠角点重算。
    /// </summary>
    static Aabb TransformAabb(Aabb bounds, Transform3D transform) {
        if (transform.IsEqualApprox(Transform3D.Identity)) {
            return bounds;
        }

        Vector3 min = bounds.Position;
        Vector3 max = bounds.End;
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

    /// <summary>
    /// 前大灯局部朝向。<see cref="SpotLight3D"/> 沿节点 -Z 发射，车辆前方是 +Z：
    /// 先绕 Y 旋转 180°（-Z → +Z），再下俯 4.5°，让近处路面也进入光锥。
    /// 这里用显式 Basis 相乘（yaw × pitchDown），不依赖 Godot 的欧拉顺序/符号约定；
    /// 等价于任务给出的 <c>Basis.FromEuler(new Vector3(-0.0785f, Mathf.Pi, 0))</c>（默认 YXZ）。
    /// </summary>
    static Basis BuildHeadlightBasis() {
        Basis yaw = new(Vector3.Up, Mathf.Pi);
        Basis pitchDown = new(Vector3.Right, -HeadlightPitch);
        return yaw * pitchDown;
    }

    static void AddHeadlight(Node3D parent, string name, Vector3 position, Basis basis) {
        var light = new SpotLight3D {
            Name = name,
            Position = position,
            Basis = basis,
            LightColor = new Color(1.0f, 0.95f, 0.85f),
            LightEnergy = HeadlightEnergy,
            SpotRange = 70f,
            SpotAngle = 38f,
            SpotAngleAttenuation = 1.0f,
            ShadowEnabled = false,
            // 车灯在 100 m 起淡出，120 m 完全剔除；即使 SpotRange 更大也不会拖垮灯光预算。
            DistanceFadeEnabled = true,
            DistanceFadeBegin = 100f,
            DistanceFadeLength = 120f,
        };
        light.SetMeta(BaseEnergyMeta, HeadlightEnergy);
        parent.AddChild(light);
    }

    static void AddTaillight(Node3D parent, string name, Vector3 position) {
        var light = new OmniLight3D {
            Name = name,
            Position = position,
            LightColor = new Color(1.0f, 0.15f, 0.08f),
            LightEnergy = TaillightEnergy,
            OmniRange = 3.5f,
            OmniAttenuation = 1.0f,
            ShadowEnabled = false,
        };
        light.SetMeta(BaseEnergyMeta, TaillightEnergy);
        parent.AddChild(light);
    }

    /// <summary>
    /// 当前车灯开关：默认跟随 <see cref="MaterialGlobals.LampsOn"/>（<c>sun_data.lamps</c>）；
    /// <c>BUSDRIVER_HEADLIGHTS=1/0</c> 强制开/关，供夜景与白天 A/B 对比。
    /// </summary>
    static bool ResolveLampsOn() {
        string? overrideValue = System.Environment.GetEnvironmentVariable("BUSDRIVER_HEADLIGHTS");
        if (overrideValue == "1") {
            return true;
        }
        if (overrideValue == "0") {
            return false;
        }
        return MaterialGlobals.LampsOn;
    }
}
