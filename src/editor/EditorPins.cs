using System;
using System.Collections.Generic;
using System.Diagnostics;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Pin categories exposed to HUD/selection/tests. The actual colour comes from the official
/// <c>ico_node_*</c> DDS textures (see <see cref="EditorPins.TextureNameFor"/>); the user-facing colour
/// words (red origin / green node / blue sign / yellow cut plane / orange bus stop) describe how the
/// shipped textures look — this code never tints them.
/// </summary>
public enum EditorPinCategory {
    /// <summary>红 = origin 节点（<c>ico_node_in.dds</c>，MBD node flag bit0 = 1）。</summary>
    Origin = 0,

    /// <summary>绿 = 普通 MBD 节点（<c>ico_node_all.dds</c>，flag bit0 = 0）。</summary>
    Node = 1,

    /// <summary>蓝 = 道路 sign 记录（<c>ico_node_sign.dds</c>）。</summary>
    Sign = 2,

    /// <summary>黄 = cut plane 两端点（<c>ico_node_cut.dds</c>）。</summary>
    CutPlane = 3,

    /// <summary>橙 = 公交车站（<c>ico_node_start.dds</c> —— 原版文件名有误导，车站实际用这张）。</summary>
    BusStop = 4,
}

/// <summary>One editor pin: a textured marker for an editable point of the map.</summary>
public readonly struct EditorPin {
    public Vector3 Position { get; init; }
    public EditorPinCategory Category { get; init; }

    /// <summary>Official <c>ico_node_*</c> texture stem used for this pin (no tint applied).</summary>
    public string TextureStem { get; init; }

    /// <summary>Owning MBD origin index (for selection/HUD).</summary>
    public uint OriginIndex { get; init; }

    /// <summary>MBD node index, or <see cref="NoNode"/> for record-only pins (sign).</summary>
    public uint NodeIndex { get; init; }

    public const uint NoNode = uint.MaxValue;

    public override string ToString() =>
        $"{Category}({TextureStem}) origin={OriginIndex} " +
        $"node={(NodeIndex == NoNode ? "-" : NodeIndex.ToString())} " +
        $"@({Position.X:F1},{Position.Y:F1},{Position.Z:F1})";
}

/// <summary>
/// Editor pin layer (E4a), faithful to the original editor's node markers:
///
/// <list type="bullet">
/// <item>Every MBD node gets a pin; the texture is chosen by the node record's <c>flag</c> bit 0:
///   set → <c>ico_node_in.dds</c> (red, "origin node"), clear → <c>ico_node_all.dds</c> (green).</item>
/// <item>Origins get a pin at their anchor node: <c>ico_node_in.dds</c> by default,
///   <c>ico_node_mission.dds</c> for MissionPoint, <c>ico_node_in_nt.dds</c> for NoTraffic roads.</item>
/// <item>Road sign records → <c>ico_node_sign.dds</c>; cut-plane endpoints → <c>ico_node_cut.dds</c>;
///   bus stops → <c>ico_node_start.dds</c>.</item>
/// <item>Selection overlay → <c>ico_node_sel.dds</c>.</item>
/// </list>
///
/// <para><b>Textures are authoritative</b>: each DDS is already 16×16 RGB with the colour baked in
/// (no alpha, 5 mips), so this class loads them through the normal <c>Cache.LoadMat</c> →
/// <c>DdsTextureFactory</c> chain and renders them unshaded/nearest, <b>without tinting</b>.</para>
///
/// <para><b>12 px screen size</b> (original: 12×12 px, half width 6.0 at <c>0x6AB250</c>, axis-aligned,
/// no rotation, no distance scaling). The camera is a fixed top-down camera, so the world size that
/// yields N pixels is analytically <c>N × 2·height·tan(fov/2) / viewportHeight</c>; the instance
/// transforms are rebuilt when the height/viewport changes (no per-vertex shader needed).</para>
///
/// <para><b>TODO (E4b)</b>: per-item purple <c>ico_node_item.dds</c> layer (draw order geometry → item →
/// sign → cut plane), height marker <c>ico_height_sel.dds</c>, and the world-space start signal
/// (<c>startpos.mat</c>) instead of a pin.</para>
/// </summary>
public partial class EditorPins : Node3D {
    public const string RadiusEnv = "BUSDRIVER_EDITOR_PIN_RADIUS";
    public const float DefaultRadius = 6000f;

    /// <summary>Original pin size: 12×12 screen pixels (half width 6.0).</summary>
    public const float PinPixelSize = 12f;

    public const string NodeOriginTexture = "ico_node_in";
    public const string NodeTexture = "ico_node_all";
    public const string NodeNoTrafficTexture = "ico_node_in_nt";
    public const string SignTexture = "ico_node_sign";
    public const string CutPlaneTexture = "ico_node_cut";
    public const string BusStopTexture = "ico_node_start";
    public const string MissionPointTexture = "ico_node_mission";
    public const string SelectionTexture = "ico_node_sel";
    public const string ItemTexture = "ico_node_item";
    public const string HeightSelectionTexture = "ico_height_sel";

    const string MaterialDir = "/material/editor/";

    static readonly int CategoryCount = Enum.GetValues<EditorPinCategory>().Length;

    /// <summary>Fallback colours when a DDS cannot be loaded (normally never used: textures load from base).</summary>
    static readonly Color OriginColor = new(1f, 0.15f, 0.15f);
    static readonly Color NodeColor = new(0.15f, 1f, 0.3f);
    static readonly Color SignColor = new(0.2f, 0.55f, 1f);
    static readonly Color CutPlaneColor = new(1f, 0.9f, 0.1f);
    static readonly Color BusStopColor = new(1f, 0.55f, 0.1f);

    /// <summary>Ground-plane Y offsets per category so overlapping pins do not z-fight.</summary>
    static readonly float[] CategoryLift = [0.16f, 0.04f, 0.12f, 0.20f, 0.24f];

    sealed class PinLayer {
        public required MultiMeshInstance3D Instance;
        public required MultiMesh MultiMesh;
        public required List<int> Indices;
    }

    readonly List<EditorPin> _pins = [];
    readonly List<int>[] _pinsByCategory;
    readonly Dictionary<string, PinLayer> _layers = new(StringComparer.Ordinal);
    readonly Dictionary<string, Texture2D?> _textures = new(StringComparer.Ordinal);
    readonly HashSet<string> _missingTextures = new(StringComparer.Ordinal);

    MeshInstance3D? _selectionMarker;
    EditorPin? _selected;
    float _pinWorldSize = 1f;

    public EditorPins() {
        _pinsByCategory = new List<int>[CategoryCount];
        for (int i = 0; i < CategoryCount; i++) {
            _pinsByCategory[i] = [];
        }
    }

    public bool UseIconTextures { get; set; } = true;

    /// <summary>Only pins within this XZ radius of the camera centre are built (0 = no limit).</summary>
    public float BuildRadius { get; set; } = DefaultRadius;

    public IReadOnlyList<EditorPin> Pins => _pins;

    public int TotalPinCount => _pins.Count;

    public long LastBuildMilliseconds { get; private set; }

    /// <summary>Current world-space size of one pin quad (12 px expressed in metres).</summary>
    public float PinWorldSize => _pinWorldSize;

    public int LoadedTextureCount => _textures.Count;

    public IReadOnlyCollection<string> LoadedTextureNames => _textures.Keys;

    public IReadOnlyCollection<string> MissingTextures => _missingTextures;

    public int PinCount(EditorPinCategory category) => _pinsByCategory[(int)category].Count;

    /// <summary>Pins currently drawing a given official texture (e.g. "ico_node_in").</summary>
    public int PinCountByTexture(string textureStem) {
        int count = 0;
        for (int i = 0; i < _pins.Count; i++) {
            if (_pins[i].TextureStem == textureStem) {
                count++;
            }
        }

        return count;
    }

    public bool HasSelection => _selected != null;

    public string SelectionTextureName => SelectionTexture;

    /// <summary>Category → official icon stem (geometry/item layer defaults).</summary>
    public static string TextureNameFor(EditorPinCategory category) => category switch {
        EditorPinCategory.Origin => NodeOriginTexture,
        EditorPinCategory.Node => NodeTexture,
        EditorPinCategory.Sign => SignTexture,
        EditorPinCategory.CutPlane => CutPlaneTexture,
        EditorPinCategory.BusStop => BusStopTexture,
        _ => NodeTexture,
    };

    public static Color ColorFor(EditorPinCategory category) => category switch {
        EditorPinCategory.Origin => OriginColor,
        EditorPinCategory.Node => NodeColor,
        EditorPinCategory.Sign => SignColor,
        EditorPinCategory.CutPlane => CutPlaneColor,
        EditorPinCategory.BusStop => BusStopColor,
        _ => Colors.White,
    };

    // ------------------------------------------------------------------ texture loading

    /// <summary>Loads an official editor icon through the normal mat→tobj→DDS chain (cached per stem).</summary>
    Texture2D? LoadIcon(string stem) {
        if (_textures.TryGetValue(stem, out Texture2D? cached)) {
            return cached;
        }

        Texture2D? texture = null;
        try {
            string matPath = MaterialDir + stem + ".mat";
            if (Cache.LoadMat(matPath) is { tobjs.Length: > 0 } mat && mat.tobjs[0]?.ImageData != null) {
                texture = DdsTextureFactory.CreateTexture(mat.tobjs[0].ImageData, mat.tobjs[0].tobjPath);
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] pin icon '{stem}' failed: {e.Message}");
        }

        if (texture == null && _missingTextures.Add(stem)) {
            GD.PushWarning($"[map-editor] pin icon '{stem}' missing; using colour fallback quad");
        }

        _textures[stem] = texture;
        return texture;
    }

    // ------------------------------------------------------------------ build

    /// <summary>
    /// Builds the pin set from the open document. <paramref name="centerXz"/> + <see cref="BuildRadius"/>
    /// limit the build to the visible area (0 radius keeps everything).
    /// </summary>
    public void Build(IMapEditorDocument document, Vector3 centerXz) {
        var stopwatch = Stopwatch.StartNew();
        ClearPins();

        MbdFile map = document.Map;
        uint originCount = map.originCount;
        for (uint i = 0; i < originCount; i++) {
            Origin? origin = document.GetOrigin(i);
            if (origin == null) {
                continue;
            }

            switch (origin) {
                case MbdFile.BusStop busStop:
                    AddIfVisible(i, busStop.nodeIndex, EditorPinCategory.BusStop, BusStopTexture, document, centerXz);
                    continue;
                case MbdFile.CutPlane cutPlane:
                    AddIfVisible(i, cutPlane.index1, EditorPinCategory.CutPlane, CutPlaneTexture, document, centerXz);
                    AddIfVisible(i, cutPlane.index2, EditorPinCategory.CutPlane, CutPlaneTexture, document, centerXz);
                    continue;
                case MbdFile.Road road:
                    AddSignPins(i, road, document, centerXz);
                    string originTexture = GameFlags.GetFlag(road.flag, 0x400000u)
                        ? NodeNoTrafficTexture
                        : NodeOriginTexture;
                    AddIfVisible(i, document.TryGetOriginAnchorNode(i, out uint roadAnchor) ? roadAnchor : EditorPin.NoNode,
                        EditorPinCategory.Origin, originTexture, document, centerXz);
                    continue;
                case MbdFile.MissionPoint missionPoint:
                    AddIfVisible(i,
                        missionPoint.nodeIndexs is { Length: > 0 } ? missionPoint.nodeIndexs[0] : EditorPin.NoNode,
                        EditorPinCategory.Origin, MissionPointTexture, document, centerXz);
                    continue;
                default:
                    AddIfVisible(i, document.TryGetOriginAnchorNode(i, out uint anchor) ? anchor : EditorPin.NoNode,
                        EditorPinCategory.Origin, NodeOriginTexture, document, centerXz);
                    continue;
            }
        }

        // Every MBD node gets a pin; the red/green colour comes from the node flag bit 0.
        for (uint nodeIndex = 0; nodeIndex < map.nodeCount; nodeIndex++) {
            MbdNode? node = map.nodes[nodeIndex];
            if (node == null) {
                continue;
            }

            var position = new Vector3(node.position.x, node.position.y, node.position.z);
            if (!IsVisible(position, centerXz)) {
                continue;
            }

            // Node layer: texture is decided by the node flag bit 0 (red origin node vs green node);
            // the category stays "Node" so HUD counts and tests keep a stable node bucket.
            bool isOriginNode = (node.flag & 1u) != 0u;
            AddPin(new EditorPin {
                Position = position,
                Category = EditorPinCategory.Node,
                TextureStem = isOriginNode ? NodeOriginTexture : NodeTexture,
                OriginIndex = node.thisOrigin < originCount ? node.thisOrigin : 0,
                NodeIndex = nodeIndex,
            });
        }

        EnsureSelectionMarker();
        BuildMeshes();
        LastBuildMilliseconds = stopwatch.ElapsedMilliseconds;
    }

    void AddSignPins(uint roadOriginIndex, MbdFile.Road road, IMapEditorDocument document, Vector3 centerXz) {
        if (road.signs == null || road.signs.Length == 0) {
            return;
        }

        for (int s = 0; s < road.signs.Length; s++) {
            MbdFile.SignData sign = road.signs[s];
            Vec3 position;
            try {
                position = SignPlacement.ResolveSignFrame(document.Map, road, sign).Position;
            } catch (Exception) {
                continue;
            }

            var world = new Vector3(position.x, position.y, position.z);
            if (!IsVisible(world, centerXz)) {
                continue;
            }

            AddPin(new EditorPin {
                Position = world,
                Category = EditorPinCategory.Sign,
                TextureStem = SignTexture,
                OriginIndex = roadOriginIndex,
                NodeIndex = EditorPin.NoNode,
            });
        }
    }

    void AddIfVisible(uint originIndex, uint nodeIndex, EditorPinCategory category, string textureStem,
        IMapEditorDocument document, Vector3 centerXz) {
        Vec3 position;
        if (nodeIndex != EditorPin.NoNode) {
            position = document.GetNodePosition(nodeIndex);
        } else if (!document.TryGetOriginCenter(originIndex, out position)) {
            return;
        }

        var world = new Vector3(position.x, position.y, position.z);
        if (!IsVisible(world, centerXz)) {
            return;
        }

        AddPin(new EditorPin {
            Position = world,
            Category = category,
            TextureStem = textureStem,
            OriginIndex = originIndex,
            NodeIndex = nodeIndex,
        });
    }

    bool IsVisible(Vector3 position, Vector3 centerXz) {
        if (BuildRadius <= 0f) {
            return true;
        }

        float dx = position.X - centerXz.X;
        float dz = position.Z - centerXz.Z;
        return dx * dx + dz * dz <= BuildRadius * BuildRadius;
    }

    void AddPin(EditorPin pin) {
        _pinsByCategory[(int)pin.Category].Add(_pins.Count);
        _pins.Add(pin);
    }

    void ClearPins() {
        _pins.Clear();
        foreach (List<int> list in _pinsByCategory) {
            list.Clear();
        }

        foreach (PinLayer layer in _layers.Values) {
            layer.Indices.Clear();
            layer.MultiMesh.InstanceCount = 0;
            layer.Instance.Visible = false;
        }

        _selected = null;
        if (_selectionMarker != null) {
            _selectionMarker.Visible = false;
        }
    }

    // ------------------------------------------------------------------ rendering

    void BuildMeshes() {
        var byTexture = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < _pins.Count; i++) {
            string stem = _pins[i].TextureStem;
            if (!byTexture.TryGetValue(stem, out List<int>? list)) {
                list = [];
                byTexture[stem] = list;
            }

            list.Add(i);
        }

        foreach ((string stem, List<int> indices) in byTexture) {
            PinLayer layer = EnsureLayer(stem);
            layer.Indices.Clear();
            layer.Indices.AddRange(indices);
            layer.MultiMesh.InstanceCount = indices.Count;
            layer.Instance.Visible = indices.Count > 0;
            for (int i = 0; i < indices.Count; i++) {
                layer.MultiMesh.SetInstanceTransform(i, PinTransform(_pins[indices[i]], _pinWorldSize));
            }
        }

        foreach ((string stem, PinLayer layer) in _layers) {
            if (!byTexture.ContainsKey(stem)) {
                layer.Indices.Clear();
                layer.MultiMesh.InstanceCount = 0;
                layer.Instance.Visible = false;
            }
        }

        UpdateSelectionTransform();
    }

    PinLayer EnsureLayer(string stem) {
        if (_layers.TryGetValue(stem, out PinLayer? existing)) {
            return existing;
        }

        Texture2D? texture = UseIconTextures ? LoadIcon(stem) : null;
        var material = new StandardMaterial3D {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoTexture = texture,
            AlbedoColor = texture == null ? FallbackColorFor(stem) : Colors.White,
            NoDepthTest = true,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.Nearest,
            Transparency = BaseMaterial3D.TransparencyEnum.Disabled,
        };

        var instance = new MultiMeshInstance3D {
            Name = $"pins_{stem}",
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = material,
        };
        AddChild(instance);

        var multiMesh = new MultiMesh {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = new QuadMesh { Size = Vector2.One },
            InstanceCount = 0,
        };
        instance.Multimesh = multiMesh;

        var layer = new PinLayer { Instance = instance, MultiMesh = multiMesh, Indices = [] };
        _layers[stem] = layer;
        return layer;
    }

    static Color FallbackColorFor(string stem) => stem switch {
        NodeOriginTexture => OriginColor,
        NodeTexture => NodeColor,
        SignTexture => SignColor,
        CutPlaneTexture => CutPlaneColor,
        BusStopTexture => BusStopColor,
        MissionPointTexture => new Color(0.34f, 0.47f, 1f),
        NodeNoTrafficTexture => OriginColor,
        _ => Colors.Magenta,
    };

    /// <summary>
    /// Recomputes the world-space pin size for the current top-down camera so pins stay 12 px:
    /// <c>worldPerPixel = 2·height·tan(fov/2) / viewportHeight</c>, pin = 12 × that.
    /// </summary>
    public void RebuildScale(EditorCamera camera) {
        float viewportHeight = camera.GetViewport().GetVisibleRect().Size.Y;
        if (viewportHeight <= 0f) {
            return;
        }

        float worldPerPixel = 2f * Mathf.Max(camera.CameraHeight, 1f)
                              * Mathf.Tan(Mathf.DegToRad(camera.Fov) * 0.5f) / viewportHeight;
        float size = PinPixelSize * worldPerPixel;
        if (Mathf.Abs(size - _pinWorldSize) <= 1e-5f) {
            return;
        }

        _pinWorldSize = size;
        foreach (PinLayer layer in _layers.Values) {
            for (int i = 0; i < layer.Indices.Count; i++) {
                layer.MultiMesh.SetInstanceTransform(i, PinTransform(_pins[layer.Indices[i]], _pinWorldSize));
            }
        }

        UpdateSelectionTransform();
    }

    /// <summary>Highlights the selected pin with the official <c>ico_node_sel</c> icon.</summary>
    public void SetSelected(EditorPin? pin) {
        _selected = pin;
        UpdateSelectionTransform();
    }

    void EnsureSelectionMarker() {
        if (_selectionMarker != null) {
            return;
        }

        Texture2D? texture = UseIconTextures ? LoadIcon(SelectionTexture) : null;
        _selectionMarker = new MeshInstance3D {
            Name = "pin_selected",
            Mesh = new QuadMesh { Size = Vector2.One },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                AlbedoTexture = texture,
                AlbedoColor = Colors.White,
                NoDepthTest = true,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                TextureFilter = BaseMaterial3D.TextureFilterEnum.Nearest,
            },
            Visible = false,
        };
        AddChild(_selectionMarker);
    }

    void UpdateSelectionTransform() {
        if (_selectionMarker == null) {
            return;
        }

        if (_selected is not EditorPin selected) {
            _selectionMarker.Visible = false;
            return;
        }

        _selectionMarker.Visible = true;
        Vector3 position = selected.Position;
        position.Y += CategoryLift[(int)selected.Category] + 0.08f;
        _selectionMarker.GlobalPosition = position;
        _selectionMarker.Scale = Vector3.One * _pinWorldSize * 1.25f;
        _selectionMarker.Rotation = new Vector3(-Mathf.Pi / 2f, 0f, 0f);
    }

    static Transform3D PinTransform(EditorPin pin, float size) {
        var basis = new Basis(Vector3.Right, -Mathf.Pi / 2f).Scaled(Vector3.One * size);
        var position = pin.Position;
        position.Y += CategoryLift[(int)pin.Category];
        return new Transform3D(basis, position);
    }

    /// <summary>
    /// Adds a pin even when it lies outside the current camera-radius filter, so a selection made at
    /// one place stays visible after panning/zooming away (E4b selection retention).
    /// </summary>
    public void EnsurePin(EditorPin pin) {
        foreach (EditorPin existing in _pins) {
            if (IsSamePin(existing, pin)) {
                return;
            }
        }

        AddPin(pin);
        PinLayer layer = EnsureLayer(pin.TextureStem);
        int instanceIndex = layer.Indices.Count;
        layer.Indices.Add(_pins.Count - 1);
        layer.MultiMesh.InstanceCount = layer.Indices.Count;
        layer.MultiMesh.SetInstanceTransform(instanceIndex, PinTransform(pin, _pinWorldSize));
        layer.Instance.Visible = true;
        UpdateSelectionTransform();
    }

    static bool IsSamePin(EditorPin a, EditorPin b) =>
        a.Category == b.Category && a.OriginIndex == b.OriginIndex && a.NodeIndex == b.NodeIndex
        && a.Position.DistanceSquaredTo(b.Position) <= 1e-4f;

    // ------------------------------------------------------------------ picking

    /// <summary>
    /// Screen-space pick: the nearest pin whose projected centre lies within
    /// <paramref name="maxPixels"/> of the click. Pins are drawn on top of the map, so this runs before
    /// the E3 collider/projection fallbacks.
    /// </summary>
    public bool TryPickScreen(Camera3D camera, Vector2 screenPosition, float maxPixels, out EditorPin pin) {
        pin = default;
        if (camera == null || _pins.Count == 0) {
            return false;
        }

        float best = maxPixels;
        bool found = false;
        for (int i = 0; i < _pins.Count; i++) {
            EditorPin candidate = _pins[i];
            if (camera.IsPositionBehind(candidate.Position)) {
                continue;
            }

            Vector2 projected = camera.UnprojectPosition(candidate.Position);
            float distance = projected.DistanceTo(screenPosition);
            // Strict "<" keeps the first pin on ties: origin pins are added before node dots, so a red
            // origin marker wins over a green node dot drawn at the same position.
            if (distance >= best) {
                continue;
            }

            best = distance;
            pin = candidate;
            found = true;
        }

        return found;
    }
}
