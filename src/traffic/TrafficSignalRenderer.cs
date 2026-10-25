using System;
using System.Collections.Generic;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;
using Godot;

namespace BusDriver.Traffic;

/// <summary>
/// 路口红绿灯表现层：把 <see cref="TrafficSignalController"/> 的信号计划（来自 prefab PDD 的灯记录）
/// 实例化成场景节点，并按当前相位切换灯头状态。
///
/// <para><b>模型结构（实测 city1.pmd）</b>：每根灯杆是一个模型，灯头里每种颜色有两块 mesh——
/// <c>on_r0/on_o0/on_g0</c>（点亮态）与 <c>off_r0/off_o0/off_g0</c>（熄灭态），另有
/// <c>locator1/2/3</c> 三个 flare 位置（红/黄/绿，局部坐标约 (7.5, 7.5/7.0/6.5, -0.27)）。
/// 原版就是靠切换这些 on/off mesh 的可见性显示红黄绿——本渲染器照做，不额外造灯。
/// 若某个 mod 模型没有 on/off mesh，则退回"在 locator 位置挂自发光小球"的方案。</para>
///
/// <para><b>性能</b>：模型原型只构建一次，每根灯杆 <c>Duplicate</c>（共享 Mesh 资源）；灯杆按玩家距离
/// （<see cref="VisibleDistance"/>）懒创建/显隐，远处不建节点；灯头状态只在变化时写。全图 222 个灯头，
/// 玩家附近通常 &lt;20 根。每帧只遍历已建灯杆做一次距离比较，状态未变则零写入。</para>
/// </summary>
public partial class TrafficSignalRenderer : Node3D {
    /// <summary>灯杆模型路径（tr_light.def 的 Default 模型 1；3 个模型差异尚未取证）。</summary>
    public const string DefaultLightModelPath = "/model/traffic_light/city1.pmd";

    /// <summary>超过该距离的灯杆隐藏（米）。</summary>
    [Export] public float VisibleDistance = 260f;

    private sealed class LightVisual {
        public int PlanIndex;
        public int LightIndex;
        public Node3D Root = null!;
        /// <summary>每个颜色（红/黄/绿）的点亮 mesh（一个灯杆可能有多组灯头）。</summary>
        public readonly List<Node3D>[] On = [new(), new(), new()];
        /// <summary>每个颜色的熄灭 mesh。</summary>
        public readonly List<Node3D>[] Off = [new(), new(), new()];
        /// <summary>无 on/off mesh 时的兜底自发光灯球（每个颜色一个）。</summary>
        public readonly Node3D?[] FallbackLamps = new Node3D?[3];
        public TrafficLightState LastState = (TrafficLightState)255; // 255 = 尚未计算
        public bool Built;
    }

    private readonly List<LightVisual> _lights = new();
    private TrafficSignalController? _controller;
    private Node3D? _prototype;
    private SphereMesh? _fallbackMesh;
    private StandardMaterial3D[] _fallbackMaterials = [];
    private Vector3[] _flareOffsets = [];
    private bool _prototypeHasLampMeshes;
    private bool _configured;
    private float _visibilityTimer;

    /// <summary>当前可见（在 <see cref="VisibleDistance"/> 内且已构建）的灯杆数。</summary>
    public int VisibleLightCount { get; private set; }
    /// <summary>可见灯杆中当前恰好点亮一盏灯的灯杆数；正常应等于 <see cref="VisibleLightCount"/>。</summary>
    public int VisibleLampCount { get; private set; }
    /// <summary>已创建的灯杆节点数（懒创建后保留复用）。</summary>
    public int BuiltLightCount { get; private set; }
    /// <summary>模型/灯头构建错误数。</summary>
    public int BuildErrors { get; private set; }

    /// <summary>用信号控制器初始化：构建灯杆模型原型与灯头数据，登记所有计划的灯头。</summary>
    public void Configure(TrafficSignalController controller) {
        _controller = controller;
        _fallbackMaterials = [
            MakeLampMaterial(new Color(1f, 0.12f, 0.08f)),
            MakeLampMaterial(new Color(1f, 0.75f, 0.05f)),
            MakeLampMaterial(new Color(0.1f, 1f, 0.25f)),
        ];
        _fallbackMesh = new SphereMesh {
            Radius = 0.13f,
            Height = 0.26f,
            RadialSegments = 8,
            Rings = 4,
        };

        _prototype = PmgMeshBuilder.BuildWithReport(DefaultLightModelPath, false,
            out PmgMeshBuilder.BuildReport report, 0, false);
        if (_prototype is null || report.VisualMeshInstances == 0) {
            BuildErrors++;
            GD.PushWarning($"TrafficSignalRenderer: light model {DefaultLightModelPath} failed to build");
            _prototype = null;
            return;
        }

        _prototype.Name = "TrafficLightPrototype";
        _prototype.Visible = false;
        AddChild(_prototype);
        if (OS.GetEnvironment("BUSDRIVER_SIGNAL_DEBUG") == "1") {
            DumpModelGeometry(_prototype);
            for (int p = 0; p < controller.PlanCount; p++) {
                if (!controller.TryGetPlan(p, out var plan)) {
                    continue;
                }

                for (int l = 0; l < plan.Lights.Length; l++) {
                    TrafficSignalLight head = plan.Lights[l];
                    GD.Print($"SIGLIGHT plan={p} light={l} pos=({head.Position.x:F2},{head.Position.y:F2}," +
                             $"{head.Position.z:F2}) dir=({head.Direction.x:F3},{head.Direction.z:F3}) " +
                             $"group={head.Group} style={head.StyleIndex} yaw={Mathf.Atan2(-head.Direction.x, -head.Direction.z) * 180f / Mathf.Pi:F1}");
                }
            }
        }
        _prototypeHasLampMeshes = HasLampMeshes(_prototype);
        if (!_prototypeHasLampMeshes) {
            _flareOffsets = FindFlareOffsets(_prototype);
            BuildErrors++; // 记为"退化"：用自发光灯球兜底（模型本身仍可用）
            GD.PushWarning($"TrafficSignalRenderer: {DefaultLightModelPath} has no on/off lamp meshes; " +
                           "using emissive fallback lamps");
        }

        int lightTotal = 0;
        for (int p = 0; p < controller.PlanCount; p++) {
            if (!controller.TryGetPlan(p, out var plan)) {
                continue;
            }

            for (int l = 0; l < plan.Lights.Length; l++) {
                _lights.Add(new LightVisual { PlanIndex = p, LightIndex = l });
                lightTotal++;
            }
        }

        _configured = true;
        GD.Print($"TrafficSignalRenderer: plans={controller.PlanCount} lights={lightTotal} " +
                 $"model={DefaultLightModelPath} lampMeshes={_prototypeHasLampMeshes} " +
                 $"flareOffsets={_flareOffsets.Length}");
    }

    /// <summary>每帧由 Director 调用：按玩家距离创建/显隐灯杆，并按相位更新灯头状态。</summary>
    public void UpdateView(Vector3 player, float timeSeconds) {
        if (!_configured || _controller is null) {
            return;
        }

        // 距离显隐每 0.5 s 扫一遍即可（灯杆位置静态）。
        _visibilityTimer += 1f / 60f;
        bool rescan = _visibilityTimer >= 0.5f;
        if (rescan) {
            _visibilityTimer = 0f;
        }

        int visible = 0;
        int litPoles = 0;
        float visibleSq = VisibleDistance * VisibleDistance;
        for (int i = 0; i < _lights.Count; i++) {
            LightVisual light = _lights[i];
            if (!light.Built) {
                if (!rescan || !_controller.TryGetPlan(light.PlanIndex, out var plan)) {
                    continue;
                }

                TrafficSignalLight head = plan.Lights[light.LightIndex];
                if (DistanceSq(head, player) > visibleSq) {
                    continue;
                }

                BuildLight(light, head);
                light.Built = true;
                BuiltLightCount++;
            }

            if (rescan) {
                if (!_controller.TryGetPlan(light.PlanIndex, out var plan)) {
                    continue;
                }

                TrafficSignalLight head = plan.Lights[light.LightIndex];
                bool inRange = DistanceSq(head, player) <= visibleSq;
                light.Root.Visible = inRange;
            }

            if (!light.Root.Visible) {
                continue;
            }

            visible++;
            TrafficLightState state = _controller.GetLightState(light.PlanIndex, light.LightIndex, timeSeconds);
            if (state != light.LastState) {
                light.LastState = state;
                ApplyState(light, state);
            }

            if (CountLit(light) == 1) {
                litPoles++;
            }
        }

        VisibleLightCount = visible;
        VisibleLampCount = litPoles;
    }

    private void ApplyState(LightVisual light, TrafficLightState state) {
        int lit = (int)state;
        for (int color = 0; color < 3; color++) {
            bool on = color == lit;
            foreach (Node3D node in light.On[color]) {
                node.Visible = on;
            }

            foreach (Node3D node in light.Off[color]) {
                node.Visible = !on;
            }

            if (light.FallbackLamps[color] is { } lamp) {
                lamp.Visible = on;
            }
        }
    }

    private static int CountLit(LightVisual light) {
        int lit = 0;
        for (int color = 0; color < 3; color++) {
            bool on = false;
            foreach (Node3D node in light.On[color]) {
                if (node.Visible) {
                    on = true;
                    break;
                }
            }

            if (!on && light.FallbackLamps[color] is { Visible: true }) {
                on = true;
            }

            if (on) {
                lit++;
            }
        }
        return lit;
    }

    private void BuildLight(LightVisual light, TrafficSignalLight head) {
        var root = new Node3D { Name = $"Signal_{light.PlanIndex}_{light.LightIndex}" };
        root.Position = new Vector3(head.Position.x, head.Position.y, head.Position.z);
        // TrafficSignalLight.Direction 已经是"灯面朝向"（由 PDD 的 yaw-only 四元数解出，模型 -Z 灯面）；
        // 模型 -Z 旋转 yaw 后要指向 Direction：yaw = atan2(-dir.x, -dir.z)。
        float yaw = Mathf.Atan2(-head.Direction.x, -head.Direction.z);
        root.Rotation = new Vector3(0f, yaw, 0f);
        AddChild(root);

        if (_prototype is not null) {
            var model = (Node3D)_prototype.Duplicate();
            model.Name = "Model";
            model.Visible = true;
            root.AddChild(model);
            if (_prototypeHasLampMeshes) {
                CollectLampMeshes(model, light);
            }
        }

        if (!_prototypeHasLampMeshes) {
            for (int color = 0; color < 3; color++) {
                var lamp = new MeshInstance3D {
                    Name = $"FallbackLamp_{color}",
                    Mesh = _fallbackMesh,
                    MaterialOverride = _fallbackMaterials[color],
                    Position = color < _flareOffsets.Length ? _flareOffsets[color] : new Vector3(0f, 3f, 0f),
                    Visible = false,
                };
                root.AddChild(lamp);
                light.FallbackLamps[color] = lamp;
            }
        }

        light.Root = root;
        ApplyState(light, TrafficLightState.Red);
    }

    /// <summary>在模型实例里找 <c>on_r*/on_o*/on_g*/off_r*/off_o*/off_g*</c> 灯头 mesh。</summary>
    private static void CollectLampMeshes(Node model, LightVisual light) {
        foreach (Node child in model.GetChildren()) {
            string name = child.Name.ToString();
            if (child is Node3D node3D) {
                if (name.StartsWith("on_r", StringComparison.Ordinal)) {
                    light.On[0].Add(node3D);
                } else if (name.StartsWith("on_o", StringComparison.Ordinal)) {
                    light.On[1].Add(node3D);
                } else if (name.StartsWith("on_g", StringComparison.Ordinal)) {
                    light.On[2].Add(node3D);
                } else if (name.StartsWith("off_r", StringComparison.Ordinal)) {
                    light.Off[0].Add(node3D);
                } else if (name.StartsWith("off_o", StringComparison.Ordinal)) {
                    light.Off[1].Add(node3D);
                } else if (name.StartsWith("off_g", StringComparison.Ordinal)) {
                    light.Off[2].Add(node3D);
                }
            }

            CollectLampMeshes(child, light);
        }
    }

    private static bool HasLampMeshes(Node model) {
        foreach (Node child in model.GetChildren()) {
            string name = child.Name.ToString();
            if (name.StartsWith("on_r", StringComparison.Ordinal) || name.StartsWith("on_o", StringComparison.Ordinal)
                || name.StartsWith("on_g", StringComparison.Ordinal)) {
                return true;
            }

            if (HasLampMeshes(child)) {
                return true;
            }
        }
        return false;
    }

    private static float DistanceSq(TrafficSignalLight head, Vector3 player) {
        float dx = head.Position.x - player.X;
        float dz = head.Position.z - player.Z;
        return dx * dx + dz * dz;
    }

    /// <summary>从模型里取 <c>locator1/2/3</c> 的局部坐标（flare 位置，顺序=红/黄/绿；兜底用）。</summary>
    private static Vector3[] FindFlareOffsets(Node prototype) {
        var offsets = new Vector3[3];
        var found = new bool[3];
        Walk(prototype);
        if (found[0] && found[1] && found[2]) {
            return offsets;
        }

        return [new Vector3(0f, 3.6f, 0f), new Vector3(0f, 3.2f, 0f), new Vector3(0f, 2.8f, 0f)];

        void Walk(Node node) {
            foreach (Node child in node.GetChildren()) {
                string name = child.Name.ToString();
                if (child is Node3D node3D) {
                    for (int i = 0; i < 3; i++) {
                        if (name == $"locator{i + 1}") {
                            offsets[i] = node3D.Position;
                            found[i] = true;
                        }
                    }
                }

                Walk(child);
            }
        }
    }

    /// <summary>临时取证：打印模型/灯头 mesh 的 AABB（判断灯面朝向、悬臂方向）。</summary>
    private static void DumpModelGeometry(Node node) {
        foreach (Node child in node.GetChildren()) {
            if (child is MeshInstance3D meshInstance && meshInstance.Mesh is not null) {
                Aabb aabb = meshInstance.Mesh.GetAabb();
                GD.Print($"SIGGEO name='{meshInstance.Name}' pos=({meshInstance.Position.X:F2}," +
                         $"{meshInstance.Position.Y:F2},{meshInstance.Position.Z:F2}) " +
                         $"aabbPos=({aabb.Position.X:F2},{aabb.Position.Y:F2},{aabb.Position.Z:F2}) " +
                         $"aabbSize=({aabb.Size.X:F2},{aabb.Size.Y:F2},{aabb.Size.Z:F2})");
            }
            DumpModelGeometry(child);
        }
    }

    private static StandardMaterial3D MakeLampMaterial(Color color) => new() {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        AlbedoColor = color,
        EmissionEnabled = true,
        Emission = color,
        EmissionEnergyMultiplier = 2.5f,
        DisableReceiveShadows = true,
    };
}
