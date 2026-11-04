using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using BusDriver.ConsoleHosts;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using BusDriver.Core.Terminal;
using BusDriver.World;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Map-editor controller (E3): owns the open document, the world chunk view, selection, editing
/// commands and the console host surface.
///
/// <para><b>Scope of E3.</b> Open a map (default <c>test-default</c>), browse with a free camera, click
/// an origin, nudge/drag it on the ground plane with grid snapping, write the tail "Run Map start" (S)
/// and editor camera (C), undo/redo and save atomically into the user map directory
/// (<c>BUSDRIVER_EDITOR_HOME</c> overrides it). There is no original editor skin yet (E5) and no
/// undo for structural CRUD (E2/E4).</para>
///
/// <para><b>文档模型</b>：当前使用 <see cref="IMapEditorDocument"/> 的过渡实现
/// <see cref="MbdFileEditorDocument"/>（直接包 <see cref="MbdFile"/> + <see cref="MbdTailBlock"/>）。
/// E2-lite 的 <c>BusDriver.Core.Editor.MbdDocument</c> 落地后只需替换
/// <see cref="CreateDocument"/> 的返回值。</para>
///
/// <para><b>HUD</b>（E3 是纯 Label，无 editorhud.sii 皮肤）：地图路径、origin/node/已生成节点计数、
/// 40 B 尾块的起点/相机/V7、选中 origin/node 与其世界坐标、dirty/undo 深度、网格步长、相机速度与
/// 最近一次操作/错误。</para>
/// </summary>
public partial class MapEditorController : Node3D {
    public const string MapEnv = "BUSDRIVER_EDITOR_MAP";
    public const string DefaultMapName = "bus1";
    public const string LoadAllEnv = "BUSDRIVER_EDITOR_LOAD_ALL";

    [Export] public float GridStep = 1f;

    /// <summary>
    /// Load every chunk up front (E3/E4a behaviour). Default is streaming (E4b); set
    /// <c>BUSDRIVER_EDITOR_LOAD_ALL=1</c> to load the whole map.
    /// </summary>
    public bool LoadWholeMap;

    public IMapEditorDocument? Document { get; private set; }
    public uint? SelectedOrigin { get; private set; }
    public uint? SelectedNode { get; private set; }

    /// <summary>Selected coloured pin (E4a); null when the selection came from the E3 mesh fallback.</summary>
    public EditorPin? SelectedPin { get; private set; }

    public EditorCamera? EditorCamera { get; set; }
    public Node3D? MapRoot { get; set; }
    public Label? Hud { get; set; }

    /// <summary>Coloured node-pin layer (E4a).</summary>
    public EditorPins? Pins => _pins;

    /// <summary>Bottom toolbar HUD (E4a).</summary>
    public EditorHud? BottomHud => _bottomHud;

    /// <summary>Floating Model/type property editor (E5).</summary>
    public ModelPropertyEditor? PropertyEditor => _propertyEditor;

    /// <summary>Road Edge Properties page (original editor dialog).</summary>
    public RoadPropertyEditor? RoadEditor => _roadEditor;

    /// <summary>Prefab Edge Properties page (original editor dialog).</summary>
    public PrefabPropertyEditor? PrefabEditor => _prefabEditor;

    /// <summary>Signs Properties page, opened from the Road page's "Edit Signs".</summary>
    public SignPropertyEditor? SignEditor => _signEditor;

    /// <summary>Misc Item Properties page (BusStop origins).</summary>
    public BusStopPropertyEditor? BusStopEditor => _busStopEditor;

    /// <summary>City Item Properties page (City origins).</summary>
    public CityPropertyEditor? CityEditor => _cityEditor;

    /// <summary>Buildings Edge Properties page (Building origins).</summary>
    public BuildingPropertyEditor? BuildingEditor => _buildingEditor;

    /// <summary>Mover Properties page (Mover origins).</summary>
    public MoverPropertyEditor? MoverEditor => _moverEditor;

    /// <summary>Mission Model Item Properties page (MissionModel origins).</summary>
    public MissionModelPropertyEditor? MissionModelEditor => _missionModelEditor;

    /// <summary>True while any item-properties window is visible.</summary>
    public bool AnyPropertyWindowOpen =>
        _propertyEditor?.IsOpen == true
        || _roadEditor?.IsOpen == true
        || _prefabEditor?.IsOpen == true
        || _signEditor?.IsOpen == true
        || _busStopEditor?.IsOpen == true
        || _cityEditor?.IsOpen == true
        || _buildingEditor?.IsOpen == true
        || _moverEditor?.IsOpen == true
        || _missionModelEditor?.IsOpen == true;

    /// <summary>Wireframe selection overlay (no centre marker; the official selected pin marks the point).</summary>
    public SelectionOverlay? Overlay => _overlay;

    /// <summary>
    /// True while "detail mode" is armed (toggled with P): the next left click on a node opens its
    /// detail/property page instead of starting a drag. Opening the page disarms the mode again.
    /// </summary>
    public bool DetailMode { get; private set; }

    /// <summary>HUD "Current Edit Mode" value.</summary>
    public string EditMode =>
        DetailMode ? "Detail" : _dragActive ? "Move" : SelectedPin != null ? "Select" : "None";

    /// <summary>HUD "Current Item Type" value.</summary>
    public string CurrentItemType =>
        SelectedOrigin is uint selected && Document?.GetOrigin(selected) is Origin origin
            ? origin.GetType().Name
            : "None";

    /// <summary>True when the last editor operation failed (HUD/`editor info` report it in red).</summary>
    public bool LastOperationFailed { get; private set; }

    public string LastMessage { get; private set; } = "";

    public string CurrentMapPath => _mapPath;

    public string CurrentMapName => NameFromPath(_mapPath);

    /// <summary>Number of spawned Node3D roots matched to an origin index (diagnostics/HUD).</summary>
    public int SpawnedOriginNodeCount => _spawnedNodes.Count;

    /// <summary>Chunks currently streamed in (<c>WorldChunkManager.LoadedChunkCount</c>).</summary>
    public int LoadedChunkCount => _manager?.LoadedChunkCount ?? 0;

    /// <summary>Total chunks described by the map metadata (loaded or not).</summary>
    public int TotalChunkCount => _manager?.TotalChunkCount ?? 0;

    /// <summary>Current streaming load radius (derived from the top-down camera's visible ground area).</summary>
    public float CurrentLoadRadius { get; private set; } = 512f;

    /// <summary>Current streaming unload radius (1.6 × <see cref="CurrentLoadRadius"/>).</summary>
    public float CurrentUnloadRadius { get; private set; } = 768f;

    /// <summary>Visible ground radius from the camera height/FOV/aspect (before margin/clamp).</summary>
    public float CurrentViewRadius { get; private set; }

    /// <summary>Pins currently rendered (camera-radius filtered, plus the forced selected pin).</summary>
    public int VisiblePinCount => _pins?.TotalPinCount ?? 0;

    /// <summary>True when the editor is in streaming mode and the manager is streaming.</summary>
    public bool StreamingActive => !LoadWholeMap && _manager?.StreamingEnabled == true;

    /// <summary>Self-test override of the pin filter radius (metres; null = derive from LoadRadius).</summary>
    public float? PinRadiusOverride { get; set; }

    /// <summary>True when the chunk containing <paramref name="worldPosition"/> is fully loaded.</summary>
    public bool IsPositionLoaded(Vector3 worldPosition) => _manager?.IsPositionLoaded(worldPosition) == true;

    public bool IsMapReady {
        get {
            if (Document == null || _manager == null || !_metadataReady) {
                return false;
            }

            int total = _manager.TotalChunkCount;
            if (total == 0) {
                return true;
            }

            return LoadWholeMap
                ? _manager.LoadedChunkCount >= total
                : _manager.LoadedChunkCount > 0;
        }
    }

    readonly EditorPickService _pick = new();
    readonly Dictionary<uint, Node3D> _spawnedNodes = [];

    /// <summary>Screen-space radius (pixels) of a pin click.</summary>
    public const float PinPickPixels = 26f;

    SelectionOverlay? _overlay;
    EditorPins? _pins;
    EditorHud? _bottomHud;
    ModelPropertyEditor? _propertyEditor;
    RoadPropertyEditor? _roadEditor;
    PrefabPropertyEditor? _prefabEditor;
    SignPropertyEditor? _signEditor;
    BusStopPropertyEditor? _busStopEditor;
    CityPropertyEditor? _cityEditor;
    BuildingPropertyEditor? _buildingEditor;
    MoverPropertyEditor? _moverEditor;
    MissionModelPropertyEditor? _missionModelEditor;
    float _lastPinHeight = -1f;
    Vector3? _lastPinCenter;
    float _lastPinRadius = -1f;
    WorldChunkManager? _manager;
    readonly Dictionary<uint, (uint ModelNum, uint MatNum)> _spawnedModelKeys = new();
    string _mapPath = "";
    string? _physicalSourcePath;
    bool _metadataReady;
    int _generation;

    bool _dragActive;
    uint _dragOriginIndex;
    uint _dragNodeIndex;
    Vec3 _dragNodeStart;
    Vector3 _dragAnchorHit;

    // ------------------------------------------------------------------ setup

    /// <summary>Wires the scene nodes; call once before <see cref="OpenMap"/>.</summary>
    public void Initialize(EditorCamera camera, Node3D mapRoot, Label hud) {
        EditorCamera = camera;
        MapRoot = mapRoot;
        Hud = hud;

        _overlay = new SelectionOverlay { Name = "SelectionOverlay" };
        AddChild(_overlay);

        _pins = new EditorPins { Name = "EditorPins" };
        AddChild(_pins);

        _bottomHud = new EditorHud { Name = "EditorHud", Controller = this };
        AddChild(_bottomHud);

        _propertyEditor = new ModelPropertyEditor(this);
        _propertyEditor.EnsureWindow(this);

        _roadEditor = new RoadPropertyEditor(this);
        _roadEditor.EnsureWindow(this);
        _prefabEditor = new PrefabPropertyEditor(this);
        _prefabEditor.EnsureWindow(this);
        _signEditor = new SignPropertyEditor(this);
        _signEditor.EnsureWindow(this);
        _roadEditor.Signs = _signEditor;

        _busStopEditor = new BusStopPropertyEditor(this);
        _busStopEditor.EnsureWindow(this);
        _cityEditor = new CityPropertyEditor(this);
        _cityEditor.EnsureWindow(this);
        _buildingEditor = new BuildingPropertyEditor(this);
        _buildingEditor.EnsureWindow(this);
        _moverEditor = new MoverPropertyEditor(this);
        _moverEditor.EnsureWindow(this);
        _missionModelEditor = new MissionModelPropertyEditor(this);
        _missionModelEditor.EnsureWindow(this);

        LoadWholeMap = System.Environment.GetEnvironmentVariable(LoadAllEnv) == "1";
        UpdateHud();
    }

    /// <summary>Document factory seam: production path = core <c>MbdDocument</c> (E2-lite).</summary>
    protected virtual IMapEditorDocument CreateDocument(string vfsPath) => MbdDocumentAdapter.Open(vfsPath);

    /// <summary>Same seam for already-loaded bytes (user-directory saves).</summary>
    protected virtual IMapEditorDocument CreateDocument(byte[] bytes, string sourcePath) =>
        MbdDocumentAdapter.OpenBytes(bytes, sourcePath);

    /// <summary>
    /// Map requested by the console <c>edit</c> launcher for the next editor-scene load (consumed once by
    /// <see cref="OpenDefaultMap"/>; null/empty = fall back to <c>BUSDRIVER_EDITOR_MAP</c>). This carries a
    /// map name across the console's scene switch without process-global env vars.
    /// </summary>
    public static string? PendingMapArgument { get; set; }

    /// <summary>Opens <c>BUSDRIVER_EDITOR_MAP</c> (or <c>bus1</c>) at scene start.</summary>
    public void OpenDefaultMap() {
        string requested = PendingMapArgument?.Trim() ?? "";
        PendingMapArgument = null;
        if (requested.Length == 0) {
            requested = System.Environment.GetEnvironmentVariable(MapEnv)?.Trim() ?? "";
        }
        if (requested.Length == 0) {
            requested = DefaultMapName;
        }

        OpenMap(requested, out _);
    }

    /// <summary>
    /// Resolves and opens a map. Accepts a plain name (<c>test-default</c>), a map file name
    /// (<c>test-default.mbd</c>), a VFS path (<c>/map/bus1.mbd</c>) or a user-directory save
    /// (physical path, produced by this editor). Returns immediately; chunk loading continues async.
    /// </summary>
    public bool OpenMap(string mapArgument, out string message) {
        if (!TryResolveMap(mapArgument, out string vfsPath, out string? physicalPath, out string resolveError)) {
            LastOperationFailed = true;
            message = resolveError;
            SetStatus(message, false);
            return false;
        }

        IMapEditorDocument document;
        try {
            // `physicalPath` only happens for maps this editor itself saved into the user map
            // directory (BUSDRIVER_EDITOR_HOME / Documents); base game data still goes through
            // GamePaths.Vfs. Reading those bytes is editor tooling state, not game-resource loading.
            document = physicalPath != null
                ? CreateDocument(File.ReadAllBytes(physicalPath), vfsPath)
                : CreateDocument(vfsPath);
        } catch (Exception e) {
            LastOperationFailed = true;
            message = $"edit: open '{vfsPath}' failed: {e.GetType().Name}: {e.Message}";
            SetStatus(message, false);
            return false;
        }

        _mapPath = vfsPath;
        _physicalSourcePath = physicalPath;
        Document = document;
        SelectedOrigin = null;
        SelectedNode = null;
        SelectedPin = null;
        _pins?.SetSelected(null);
        _generation++;
        _metadataReady = false;

        // Original editor opens at the map's saved camera: top-down XZ from the tail, zoom = V7.
        if (EditorCamera != null && document.Tail != null) {
            EditorCamera.SetFromTail(document.Tail.EditorCamera, document.Tail.CameraParam);
        }

        RebuildWorldView();

        LastOperationFailed = false;
        message = $"edit: opened {vfsPath} (origins={document.OriginCount}, nodes={document.NodeCount}, " +
                  $"tail={(document.Tail != null ? "40 B" : "none")})";
        SetStatus(message, true);
        return true;
    }

    /// <summary>
    /// Resolves a map argument (<c>name</c>, <c>name.mbd</c>, <c>/map/bus1.mbd</c> or a physical path) to a
    /// VFS path and optional physical path. Static so the console launcher can validate an argument before
    /// switching scenes (a bad argument would otherwise make the editor scene abort on a failed open).
    /// </summary>
    public static bool TryResolveMap(string argument, out string vfsPath, out string? physicalPath, out string error) {
        vfsPath = "";
        physicalPath = null;
        error = "";
        string trimmed = (argument ?? "").Trim().Replace('\\', '/');
        if (trimmed.Length == 0) {
            error = "edit: 地图名为空";
            return false;
        }

        if (!trimmed.StartsWith('/')) {
            string candidate = trimmed.EndsWith(".mbd", StringComparison.OrdinalIgnoreCase)
                ? "/map/" + trimmed
                : "/map/" + trimmed + ".mbd";
            if (GamePaths.Vfs.Exists(candidate)) {
                vfsPath = candidate;
                return true;
            }

            // User-directory save produced by this editor (not mounted in the VFS).
            string userPath = MapFileWriter.UserMapPath(trimmed);
            if (File.Exists(userPath)) {
                vfsPath = candidate;
                physicalPath = userPath;
                return true;
            }

            error = $"edit: map '{trimmed}' not found (VFS '{candidate}' / user '{userPath}')";
            return false;
        }

        if (GamePaths.Vfs.Exists(trimmed)) {
            vfsPath = trimmed;
            return true;
        }

        if (File.Exists(trimmed)) {
            vfsPath = trimmed;
            physicalPath = trimmed;
            return true;
        }

        error = $"edit: map '{trimmed}' not found in the mounted VFS";
        return false;
    }

    void RebuildWorldView() {
        if (_manager != null) {
            _manager.ProcessMode = ProcessModeEnum.Disabled;
            _manager.QueueFree();
            _manager = null;
        }

        if (MapRoot != null) {
            foreach (Node child in MapRoot.GetChildren()) {
                MapRoot.RemoveChild(child);
                child.Free();
            }
        }

        _spawnedNodes.Clear();
        _overlay?.Clear();

        if (Document == null) {
            return;
        }

        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = _mapPath,
            SpawnAllChunksOnReady = LoadWholeMap,
            StreamingEnabled = !LoadWholeMap,
            SpawnPrefabs = true,
            SpawnModels = true,
            SpawnBuildings = true,
            SpawnMovers = true,
            SpawnSigns = true,
            ShowMoverPaths = false,
            ShowDebugMarkers = true,
            OriginsPerFrame = 64,
        };

        AddChild(_manager);
        if (MapRoot != null) {
            _manager.MapRootPath = _manager.GetPathTo(MapRoot);
        }

        if (EditorCamera != null) {
            _manager.CameraPath = _manager.GetPathTo(EditorCamera);
            if (!LoadWholeMap) {
                // E4b: view-distance driven streaming. The manager keeps its camera-driven
                // _Process pass; we additionally recompute the radius from the top-down camera and
                // seed the initial streaming pass here.
                _manager.StreamingEnabled = true;
                _manager.SetStreamingCamera(EditorCamera);
                UpdateStreamingRadius(force: true);
                _manager.BeginStreaming();
            }
        }

        _metadataReady = true;
        UpdateHud();
    }

    /// <summary>Waits until the chunk view has spawned the map (used by the self-test/capture path).</summary>
    public async Task<bool> WaitForMapReadyAsync(float timeoutSeconds = 120f) {
        int generation = _generation;
        double deadline = Time.GetTicksMsec() / 1000.0 + timeoutSeconds;
        while (true) {
            if (generation != _generation) {
                return false;
            }

            if (IsMapReady) {
                BuildSpawnedNodeMap();
                RebuildPins();
                UpdateHud();
                return true;
            }

            if (Time.GetTicksMsec() / 1000.0 > deadline) {
                SetStatus($"edit: map load timeout after {timeoutSeconds:F0}s " +
                          $"({_manager?.LoadedChunkCount ?? 0}/{_manager?.TotalChunkCount ?? 0} chunks)", false);
                return false;
            }

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    /// <summary>Matches spawned Node3D roots to their MBD origin index from the handler naming scheme.</summary>
    public void BuildSpawnedNodeMap() {
        _spawnedNodes.Clear();
        _spawnedModelKeys.Clear();
        if (MapRoot != null) {
            CollectOriginNodes(MapRoot);
        }

        // Baseline for the "did modelNum/matNum change under me?" check used by Undo/Redo.
        if (Document != null) {
            foreach ((uint originIndex, Node3D _) in _spawnedNodes) {
                if (Document.TryReadModel(originIndex, out ModelSnapshot snapshot)) {
                    _spawnedModelKeys[originIndex] = (snapshot.ModelNum, snapshot.MatNum);
                }
            }
        }
    }

    void CollectOriginNodes(Node node) {
        foreach (Node child in node.GetChildren()) {
            if (child is Node3D node3D && TryParseOriginFromNodeName(child.Name.ToString(), out uint originIndex)) {
                if (originIndex < Document?.OriginCount && !_spawnedNodes.ContainsKey(originIndex)) {
                    _spawnedNodes[originIndex] = node3D;
                }
            }

            CollectOriginNodes(child);
        }
    }

    static readonly string[] OriginNodePrefixes = [
        "animated_model_", "mission_model_", "building_chain_", "building_", "cut_plane_",
        "bus_stop_", "prefab_", "model_", "mover_", "road_", "signs_",
    ];

    static bool TryParseOriginFromNodeName(string name, out uint originIndex) {
        originIndex = 0;
        foreach (string prefix in OriginNodePrefixes) {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) {
                continue;
            }

            string rest = name[prefix.Length..];
            int underscore = rest.IndexOf('_');
            string token = underscore >= 0 ? rest[..underscore] : rest;
            return token.Length > 0 && uint.TryParse(token, out originIndex);
        }

        return false;
    }

    /// <summary>World center of an origin (same rule as <see cref="WorldChunkIndex"/>) — self-test helper.</summary>
    public bool TryGetOriginCenter(uint originIndex, out Vector3 center) =>
        _pick.TryGetOriginCenter(Document?.Map, originIndex, out center);

    /// <summary>World position of the already-spawned node for an origin (self-test/visual check).</summary>
    public bool TryGetSpawnedOriginPosition(uint originIndex, out Vector3 position) {
        position = Vector3.Zero;
        if (!_spawnedNodes.TryGetValue(originIndex, out Node3D? node) || !GodotObject.IsInstanceValid(node)) {
            return false;
        }

        position = node.GlobalPosition;
        return true;
    }

    // ------------------------------------------------------------------ selection

    public bool SelectOrigin(uint originIndex, out string message) {
        if (Document == null) {
            message = "editor: no map open";
            return false;
        }

        Origin? origin = Document.GetOrigin(originIndex);
        if (origin == null) {
            message = $"editor: origin {originIndex} out of range (0..{Document.OriginCount - 1})";
            SetStatus(message, false);
            return false;
        }

        SelectedOrigin = originIndex;
        SelectedNode = Document.TryGetOriginAnchorNode(originIndex, out uint nodeIndex) ? nodeIndex : null;
        SelectedPin = null;
        _pins?.SetSelected(null);
        RefreshSelectionVisual();
        _propertyEditor?.RefreshForSelection(Document, SelectedOrigin);
        _roadEditor?.RefreshForSelection(Document, SelectedOrigin);
        _prefabEditor?.RefreshForSelection(Document, SelectedOrigin);
        _signEditor?.RefreshForSelection(Document, SelectedOrigin);
        _busStopEditor?.RefreshForSelection(Document, SelectedOrigin);
        _cityEditor?.RefreshForSelection(Document, SelectedOrigin);
        _buildingEditor?.RefreshForSelection(Document, SelectedOrigin);
        _moverEditor?.RefreshForSelection(Document, SelectedOrigin);
        _missionModelEditor?.RefreshForSelection(Document, SelectedOrigin);

        message = $"editor: selected origin {originIndex} ({origin.nodeType})" +
                  (SelectedNode is uint n ? $", node {n}" : ", no anchor node");
        SetStatus(message, true);
        return true;
    }

    public void ClearSelection() {
        SelectedOrigin = null;
        SelectedNode = null;
        SelectedPin = null;
        _overlay?.Clear();
        _pins?.SetSelected(null);
        CancelPropertyEditor();
        UpdateHud();
    }

    /// <summary>
    /// Click pick (mouse). E4a priority: nearest coloured pin → E3 collider/screen/distance fallback.
    /// </summary>
    public bool TrySelectScreen(Vector2 screenPosition, out string message) {
        message = "editor: nothing under the cursor";
        if (Document == null || EditorCamera == null) {
            return false;
        }

        if (TrySelectPinScreen(screenPosition, out message)) {
            return true;
        }

        if (!_pick.TryPickScreen(EditorCamera, screenPosition, Document.Map, out EditorPick pick)) {
            // Clicking empty space is normal editor behaviour, not an error state.
            SetStatus(message, true);
            return false;
        }

        return SelectOrigin(pick.OriginIndex, out message);
    }

    /// <summary>Selects the nearest coloured pin under the cursor (E4a primary pick path).</summary>
    public bool TrySelectPinScreen(Vector2 screenPosition, out string messageIndex) {
        messageIndex = "editor: no pin under the cursor";
        if (Document == null || EditorCamera == null || _pins == null) {
            return false;
        }

        if (!_pins.TryPickScreen(EditorCamera, screenPosition, PinPickPixels, out EditorPin pin)) {
            return false;
        }

        return SelectPin(pin, out messageIndex);
    }

    /// <summary>Applies a coloured-pin selection (also drives the origin/selection overlay).</summary>
    public bool SelectPin(EditorPin pin, out string message) {
        if (Document == null) {
            message = "editor: no map open";
            return false;
        }

        SelectedPin = pin;
        if (pin.OriginIndex < Document.OriginCount) {
            SelectedOrigin = pin.OriginIndex;
        }

        SelectedNode = pin.NodeIndex != EditorPin.NoNode
            ? pin.NodeIndex
            : Document.TryGetOriginAnchorNode(pin.OriginIndex, out uint anchor) ? anchor : null;

        _pins?.SetSelected(pin);
        RefreshSelectionVisual();
        _propertyEditor?.RefreshForSelection(Document, SelectedOrigin);
        _roadEditor?.RefreshForSelection(Document, SelectedOrigin);
        _prefabEditor?.RefreshForSelection(Document, SelectedOrigin);
        _signEditor?.RefreshForSelection(Document, SelectedOrigin);
        _busStopEditor?.RefreshForSelection(Document, SelectedOrigin);
        _cityEditor?.RefreshForSelection(Document, SelectedOrigin);
        _buildingEditor?.RefreshForSelection(Document, SelectedOrigin);
        _moverEditor?.RefreshForSelection(Document, SelectedOrigin);
        _missionModelEditor?.RefreshForSelection(Document, SelectedOrigin);

        string nodeText = pin.NodeIndex == EditorPin.NoNode ? "" : $", node {pin.NodeIndex}";
        message = $"editor: selected {pin.Category} pin (origin {pin.OriginIndex}{nodeText})";
        SetStatus(message, true);
        return true;
    }

    /// <summary>World-ray pick (headless self-test).</summary>
    public bool TrySelectRay(Vector3 from, Vector3 direction, out string message) {
        message = "editor: nothing along the ray";
        if (Document == null) {
            return false;
        }

        if (!_pick.TryPickRay(from, direction, Document.Map, out EditorPick pick)) {
            SetStatus(message, true);
            return false;
        }

        return SelectOrigin(pick.OriginIndex, out message);
    }

    /// <summary>Screen-space pick using an origin's projected center (self-test helper).</summary>
    public bool TrySelectOriginByProjection(uint originIndex, out string message) {
        message = $"editor: origin {originIndex} center not picked";
        if (Document == null || EditorCamera == null
            || !_pick.TryGetOriginCenter(Document.Map, originIndex, out Vector3 center)) {
            return false;
        }

        if (EditorCamera.IsPositionBehind(center)) {
            return false;
        }

        Vector2 screen = EditorCamera.UnprojectPosition(center);
        return TrySelectScreen(screen, out message);
    }

    // ------------------------------------------------------------------ editing

    /// <summary>Nudges the selected object along a world axis with grid snapping (arrow keys).</summary>
    public bool NudgeSelected(Vector3 worldDirection, bool fine, out string message) {
        message = "editor: no selection";
        if (Document == null || SelectedOrigin is not uint originIndex
            || !Document.TryGetOriginAnchorNode(originIndex, out uint nodeIndex)) {
            SetStatus(message, false);
            return false;
        }

        float step = GridStep * (fine ? 0.1f : 1f);
        Vec3 before = Document.GetNodePosition(nodeIndex);
        // Snap only the axes the nudge actually moves; snapping an untouched axis would drag a
        // free-placed object onto the grid sideways.
        var desired = new Vec3(
            MathF.Abs(worldDirection.X) > 1e-6f ? Snap(before.x + worldDirection.X * step, GridStep) : before.x,
            MathF.Abs(worldDirection.Y) > 1e-6f ? Snap(before.y + worldDirection.Y * step, GridStep) : before.y,
            MathF.Abs(worldDirection.Z) > 1e-6f ? Snap(before.z + worldDirection.Z * step, GridStep) : before.z);
        var delta = new Vec3(desired.x - before.x, desired.y - before.y, desired.z - before.z);
        if (MathF.Abs(delta.x) < 1e-5f && MathF.Abs(delta.y) < 1e-5f && MathF.Abs(delta.z) < 1e-5f) {
            message = $"editor: origin {originIndex} already on the grid at that position";
            SetStatus(message, true);
            return false;
        }

        try {
            Document.TranslateOrigin(originIndex, delta);
        } catch (Exception e) {
            message = $"editor: move failed: {e.Message}";
            SetStatus(message, false);
            return false;
        }

        RefreshOriginVisual(originIndex);
        RefreshSelectionVisual();
        Vec3 moved = Document.GetNodePosition(nodeIndex);
        message = $"editor: origin {originIndex} moved by ({delta.x:F2},{delta.y:F2},{delta.z:F2}) → " +
                  $"node {nodeIndex} = ({moved.x:F2},{moved.y:F2},{moved.z:F2})";
        SetStatus(message, true);
        return true;
    }

    /// <summary>Sets the tail "Run Map start" from the selection (S / <c>editor start</c>).</summary>
    public bool SetStartPositionFromSelection(out string message) {
        message = "editor: no selection";
        if (Document == null || SelectedOrigin is not uint originIndex) {
            SetStatus(message, false);
            return false;
        }

        // The authored start is the object's own position (its anchor node); only fall back to the
        // bounds center for data-only origins that have no node.
        Vec3 position;
        if (Document.TryGetOriginAnchorNode(originIndex, out uint nodeIndex)) {
            position = Document.GetNodePosition(nodeIndex);
        } else if (!Document.TryGetOriginCenter(originIndex, out position)) {
            SetStatus(message, false);
            return false;
        }

        try {
            Document.SetStartPosition(position);
        } catch (Exception e) {
            message = $"editor: set start failed: {e.Message}";
            SetStatus(message, false);
            return false;
        }

        message = $"editor: tail start = ({position.x:F2},{position.y:F2},{position.z:F2}) [from origin {originIndex}]";
        SetStatus(message, true);
        UpdateHud();
        return true;
    }

    /// <summary>Writes the current camera position into the tail editor-camera field (C).</summary>
    public bool SetEditorCameraFromViewport(out string message) {
        message = "editor: no camera";
        if (Document?.Tail == null || EditorCamera == null) {
            message = Document?.Tail == null ? "editor: map has no 40 B editor tail" : message;
            SetStatus(message, false);
            return false;
        }

        Vector3 position = EditorCamera.GlobalPosition;
        try {
            Document.SetEditorCamera(new Vec3(position.X, position.Y, position.Z));
        } catch (Exception e) {
            message = $"editor: set camera failed: {e.Message}";
            SetStatus(message, false);
            return false;
        }

        message = $"editor: tail camera = ({position.X:F2},{position.Y:F2},{position.Z:F2}) " +
                  $"(V7 derived = {Document.Tail?.CameraParam:F5} → height " +
                  $"{MbdTailBlock.CameraHeightForParam(Document.Tail?.CameraParam ?? 0f):F1} m)";
        SetStatus(message, true);
        UpdateHud();
        return true;
    }

    /// <summary>Moves the viewport camera to the tail editor-camera position (V, read-back check).</summary>
    public bool ApplyTailCameraToViewport(out string message) {
        message = "editor: map has no 40 B editor tail";
        if (Document?.Tail == null || EditorCamera == null) {
            SetStatus(message, false);
            return false;
        }

        Vec3 camera = Document.Tail.EditorCamera;
        EditorCamera.SetFromTail(camera, Document.Tail.CameraParam);
        message = $"editor: viewport camera ← tail xz=({camera.x:F2},{camera.z:F2}) " +
                  $"v7={Document.Tail.CameraParam:F5} height={EditorCamera.CameraHeight:F1} m";
        SetStatus(message, true);
        return true;
    }

    public bool Undo(out string message) {
        message = "editor: nothing to undo";
        if (Document == null || !Document.Undo()) {
            SetStatus(message, false);
            return false;
        }

        RefreshAfterHistoryChange();
        message = "editor: undo";
        SetStatus(message, true);
        return true;
    }

    public bool Redo(out string message) {
        message = "editor: nothing to redo";
        if (Document == null || !Document.Redo()) {
            SetStatus(message, false);
            return false;
        }

        RefreshAfterHistoryChange();
        message = "editor: redo";
        SetStatus(message, true);
        return true;
    }

    /// <summary>Atomic save into the user map directory (<c>BUSDRIVER_EDITOR_HOME/map</c>).</summary>
    public bool SaveMap(out string message) {
        message = "editor: no map open";
        if (Document == null) {
            SetStatus(message, false);
            return false;
        }

        string target = MapFileWriter.UserMapPath(CurrentMapName);
        try {
            Document.SaveAtomic(target);
        } catch (Exception e) {
            message = $"editor: save failed: {e.GetType().Name}: {e.Message}";
            SetStatus(message, false);
            return false;
        }

        message = $"editor: saved {target} ({Document.Serialize().Length} B, tail=" +
                  $"{(Document.Tail != null ? "40 B" : "none")})";
        SetStatus(message, true);
        UpdateHud();
        return true;
    }

    /// <summary>Reloads the open map from disk, discarding unsaved edits (<c>edit</c> / <c>editor reload</c>).</summary>
    public bool ReloadMap(out string message) {
        if (Document == null) {
            message = "editor: no map open";
            SetStatus(message, false);
            return false;
        }

        string path = _mapPath;
        string? physical = _physicalSourcePath;
        bool wasDirty = Document.IsDirty;
        if (!OpenMap(physical ?? path, out message)) {
            return false;
        }

        if (wasDirty) {
            message += " [unsaved edits discarded]";
        }

        return true;
    }

    // ------------------------------------------------------------------ console host surface

    public bool ConsoleEnterEditor(string mapArgument, out string message) =>
        mapArgument.Trim().Length == 0 ? ReloadMap(out message) : OpenMap(mapArgument, out message);

    public string DescribeState() {
        if (Document == null) {
            return "editor: no map open";
        }

        string tail = Document.Tail == null
            ? "none"
            : $"start=({Document.Tail.RunMapStart.x:F2},{Document.Tail.RunMapStart.y:F2},{Document.Tail.RunMapStart.z:F2}) " +
              $"camera=({Document.Tail.EditorCamera.x:F2},{Document.Tail.EditorCamera.y:F2},{Document.Tail.EditorCamera.z:F2}) " +
              $"v7={Document.Tail.CameraParam:F6} marker={Document.Tail.Marker}";

        string selection = SelectedOrigin is uint selected
            ? $"origin {selected} ({Document.GetOrigin(selected)?.nodeType})"
            : "none";

        string pins = _pins == null
            ? "none"
            : $"total={_pins.TotalPinCount} in={_pins.PinCountByTexture(EditorPins.NodeOriginTexture)} " +
              $"all={_pins.PinCountByTexture(EditorPins.NodeTexture)} " +
              $"sign={_pins.PinCountByTexture(EditorPins.SignTexture)} " +
              $"cut={_pins.PinCountByTexture(EditorPins.CutPlaneTexture)} " +
              $"stop={_pins.PinCountByTexture(EditorPins.BusStopTexture)}";

        string camera = EditorCamera == null
            ? "none"
            : $"top-down xz=({EditorCamera.GlobalPosition.X:F1},{EditorCamera.GlobalPosition.Z:F1}) " +
              $"v7={EditorCamera.V7:F5} height={EditorCamera.CameraHeight:F1}";

        return $"editor: map={CurrentMapPath} origins={Document.OriginCount} nodes={Document.NodeCount} " +
               $"spawned={_spawnedNodes.Count}\n" +
               $"  chunks={_manager?.LoadedChunkCount ?? 0}/{_manager?.TotalChunkCount ?? 0} " +
               $"dirty={Document.IsDirty} undo={Document.CanUndo} redo={Document.CanRedo}\n" +
               $"  tail: {tail}\n" +
               $"  camera: {camera}\n" +
               $"  pins: {pins}\n" +
               $"  selection: {selection}" +
               (SelectedPin is EditorPin pin ? $" pin={pin.Category}" : "") +
               (LastMessage.Length > 0 ? $"\n  last: {LastMessage}" : "");
    }

    // ------------------------------------------------------------------ visuals

    void RefreshAfterHistoryChange() {
        if (Document == null) {
            return;
        }

        if (SelectedOrigin is uint originIndex) {
            if (Document.TryReadModel(originIndex, out ModelSnapshot snapshot)) {
                if (SpawnedModelMismatch(originIndex, snapshot)) {
                    TryRebuildSpawnedModelNode(originIndex, out _);
                } else {
                    UpdateSpawnedModelTransform(originIndex);
                }
            } else {
                RefreshOriginVisual(originIndex);
            }

            RefreshSelectionVisual();
            _propertyEditor?.RefreshForSelection(Document, SelectedOrigin);
        _roadEditor?.RefreshForSelection(Document, SelectedOrigin);
        _prefabEditor?.RefreshForSelection(Document, SelectedOrigin);
        _signEditor?.RefreshForSelection(Document, SelectedOrigin);
        _busStopEditor?.RefreshForSelection(Document, SelectedOrigin);
        _cityEditor?.RefreshForSelection(Document, SelectedOrigin);
        _buildingEditor?.RefreshForSelection(Document, SelectedOrigin);
        _moverEditor?.RefreshForSelection(Document, SelectedOrigin);
        _missionModelEditor?.RefreshForSelection(Document, SelectedOrigin);
        }

        UpdateHud();
    }

    /// <summary>
    /// Pushes a Model origin's document fields to its already-spawned Node3D (E5 property apply/undo).
    /// No chunk rebuild: position/rotation/scale only, matching <c>MbdModelSpawner</c> conventions.
    /// </summary>
    public void SyncModelView(uint originIndex) {
        if (Document == null) {
            return;
        }

        if (Document.TryReadModel(originIndex, out ModelSnapshot snapshot)
            && SpawnedModelMismatch(originIndex, snapshot)) {
            TryRebuildSpawnedModelNode(originIndex, out _);
        } else {
            UpdateSpawnedModelTransform(originIndex);
        }

        RefreshSelectionVisual();
        RefreshPins(force: true);
        UpdateHud();
    }

    void UpdateSpawnedModelTransform(uint originIndex) {
        if (Document == null
            || !Document.TryReadModel(originIndex, out ModelSnapshot snapshot)
            || !_spawnedNodes.TryGetValue(originIndex, out Node3D? node)
            || !GodotObject.IsInstanceValid(node)) {
            return;
        }

        node.GlobalPosition = FsVec.ToGodot(snapshot.Position);
        node.RotationDegrees = FsVec.ToGodot(snapshot.RotationDegrees);
        node.Scale = FsVec.ToGodot(snapshot.Scale);
        _spawnedModelKeys[originIndex] = (snapshot.ModelNum, snapshot.MatNum);
    }

    /// <summary>Transform of the spawned Node3D for a Model origin (self-test sync assertion).</summary>
    public bool TryGetSpawnedModelTransform(uint originIndex, out Vector3 position, out Vector3 rotationDegrees,
        out Vector3 scale) {
        position = Vector3.Zero;
        rotationDegrees = Vector3.Zero;
        scale = Vector3.One;
        if (!_spawnedNodes.TryGetValue(originIndex, out Node3D? node) || !GodotObject.IsInstanceValid(node)) {
            return false;
        }

        position = node.GlobalPosition;
        rotationDegrees = node.RotationDegrees;
        scale = node.Scale;
        return true;
    }

    // ------------------------------------------------------------------ live model rebuild (E5 patch)

    /// <summary>
    /// Applies a Model property edit and makes it visible immediately:
    /// transform changes sync the existing node; <c>modelNum</c>/<c>matNum</c> changes rebuild the
    /// origin's Node3D in place (same parent, same transform) from <c>MbdModelSpawner</c> — no chunk or
    /// whole-map reload. Origins outside the streamed range only change the document.
    /// If the new PMD/entry cannot be loaded the old node is kept and the document is left unchanged.
    /// </summary>
    public bool ApplyModelProperties(uint originIndex, ModelEdit edit, out string message) {
        if (Document == null) {
            message = "properties: no map open";
            return false;
        }

        if (!Document.TryReadModel(originIndex, out ModelSnapshot before)) {
            message = $"properties: origin {originIndex} is not a Model";
            SetStatus(message, false);
            return false;
        }

        bool needsRebuild = before.ModelNum != edit.ModelNum || before.MatNum != edit.MatNum;
        bool nodeLoaded = _spawnedNodes.TryGetValue(originIndex, out Node3D? oldNode)
                          && GodotObject.IsInstanceValid(oldNode);
        Node3D? candidate = null;
        if (needsRebuild && nodeLoaded) {
            if (!TryBuildCandidateModelNode(originIndex, before, edit, out candidate, out string buildError)) {
                message = $"properties: model rebuild failed ({buildError}); document unchanged";
                SetStatus(message, false);
                return false;
            }
        }

        try {
            _ = Document.ApplyModelEdit(originIndex, edit);
        } catch (Exception e) {
            candidate?.Free();
            message = $"properties: apply failed: {e.Message}";
            SetStatus(message, false);
            return false;
        }

        if (needsRebuild && candidate != null && nodeLoaded) {
            SwapSpawnedModelNode(originIndex, oldNode!, candidate);
        } else {
            candidate?.Free();
        }

        if (Document.TryReadModel(originIndex, out ModelSnapshot after)) {
            if (_spawnedNodes.TryGetValue(originIndex, out Node3D? node) && GodotObject.IsInstanceValid(node)) {
                ApplySnapshotTransform(node, after);
            }

            _spawnedModelKeys[originIndex] = (after.ModelNum, after.MatNum);
        }

        RefreshSelectionVisual();
        RefreshPins(force: true);
        UpdateHud();
        message = $"properties: applied Model origin {originIndex} " +
                  $"(model {edit.ModelNum}, type {edit.MatNum}, depth {edit.Distance})" +
                  (needsRebuild && nodeLoaded ? " [node rebuilt in place]" : "");
        SetStatus(message, true);
        return true;
    }

    /// <summary>Builds a candidate Model Node3D for the edited record without touching the document.</summary>
    bool TryBuildCandidateModelNode(uint originIndex, ModelSnapshot before, ModelEdit edit, out Node3D? candidate,
        out string error) {
        candidate = null;
        error = "";
        if (Document == null) {
            error = "no document";
            return false;
        }

        var temp = new MbdFile.Model(originIndex) {
            modelNum = edit.ModelNum,
            matNum = edit.MatNum,
            nodeIndex = before.NodeIndex,
            rotation = edit.RotationDegrees,
            scale = edit.Scale,
        };
        try {
            candidate = MbdModelSpawner.Spawn(Document.Map, temp, originIndex);
        } catch (Exception e) {
            error = e.Message;
            return false;
        }

        if (candidate == null) {
            error = $"model.def/PMD for modelNum {edit.ModelNum} (matNum {edit.MatNum}) is not loadable";
            return false;
        }

        return true;
    }

    /// <summary>Replaces the spawned Model node with a freshly built one under the same parent.</summary>
    void SwapSpawnedModelNode(uint originIndex, Node3D oldNode, Node3D newNode) {
        Node? parent = oldNode.GetParent();
        if (parent != null) {
            int index = oldNode.GetIndex();
            parent.RemoveChild(oldNode);
            oldNode.Free();
            parent.AddChild(newNode);
            if (index >= 0 && index < parent.GetChildCount() - 1) {
                parent.MoveChild(newNode, index);
            }
        } else {
            oldNode.Free();
            AddChild(newNode);
        }

        _spawnedNodes[originIndex] = newNode;
        if (Document != null && Document.TryReadModel(originIndex, out ModelSnapshot snapshot)) {
            ApplySnapshotTransform(newNode, snapshot);
            _spawnedModelKeys[originIndex] = (snapshot.ModelNum, snapshot.MatNum);
        }
    }

    /// <summary>Rebuilds the spawned node from the current document record (Undo/Redo path).</summary>
    bool TryRebuildSpawnedModelNode(uint originIndex, out string error) {
        error = "";
        if (Document == null || !Document.TryReadModel(originIndex, out ModelSnapshot snapshot)) {
            return false;
        }

        if (!_spawnedNodes.TryGetValue(originIndex, out Node3D? oldNode)
            || !GodotObject.IsInstanceValid(oldNode)) {
            return true; // not streamed in: document-only change
        }

        if (Document.Map.origins[originIndex] is not MbdFile.Model modelRecord) {
            return false;
        }

        Node3D? fresh = MbdModelSpawner.Spawn(Document.Map, modelRecord, originIndex);
        if (fresh == null) {
            error = $"modelNum {snapshot.ModelNum} (matNum {snapshot.MatNum}) could not be rebuilt; kept old node";
            SetStatus($"properties: {error}", false);
            return false;
        }

        SwapSpawnedModelNode(originIndex, oldNode, fresh);
        RefreshSelectionVisual();
        RefreshPins(force: true);
        UpdateHud();
        return true;
    }

    bool SpawnedModelMismatch(uint originIndex, ModelSnapshot snapshot) {
        if (!_spawnedNodes.ContainsKey(originIndex)) {
            return false;
        }

        if (!_spawnedModelKeys.TryGetValue(originIndex, out (uint ModelNum, uint MatNum) key)) {
            return true; // unknown baseline: do one rebuild to establish it
        }

        return key.ModelNum != snapshot.ModelNum || key.MatNum != snapshot.MatNum;
    }

    static void ApplySnapshotTransform(Node3D node, ModelSnapshot snapshot) {
        node.GlobalPosition = FsVec.ToGodot(snapshot.Position);
        node.RotationDegrees = FsVec.ToGodot(snapshot.RotationDegrees);
        node.Scale = FsVec.ToGodot(snapshot.Scale);
    }

    /// <summary>
    /// Identity/diagnostic info of the spawned Model node: instance id, node name and a mesh signature
    /// (resource ids of the meshes/materials) used by the self-test to prove the node was replaced and
    /// that the visible geometry/material actually changed.
    /// </summary>
    public bool TryGetSpawnedOriginNodeInfo(uint originIndex, out ulong instanceId, out string nodeName,
        out string meshSignature) {
        instanceId = 0;
        nodeName = "";
        meshSignature = "";
        if (!_spawnedNodes.TryGetValue(originIndex, out Node3D? node) || !GodotObject.IsInstanceValid(node)) {
            return false;
        }

        instanceId = node.GetInstanceId();
        nodeName = node.Name.ToString();
        var parts = new List<string>();
        CollectMeshSignature(node, parts);
        meshSignature = string.Join("|", parts);
        return true;
    }

    static void CollectMeshSignature(Node node, List<string> parts) {
        if (node is MeshInstance3D meshInstance && meshInstance.Mesh != null) {
            parts.Add($"mesh:{meshInstance.Mesh.GetInstanceId()}:surfaces:{meshInstance.Mesh.GetSurfaceCount()}");
            for (int i = 0; i < meshInstance.Mesh.GetSurfaceCount(); i++) {
                Material? material = meshInstance.Mesh.SurfaceGetMaterial(i);
                parts.Add($"mat:{material?.GetInstanceId() ?? 0}");
            }
        }

        foreach (Node child in node.GetChildren()) {
            CollectMeshSignature(child, parts);
        }
    }

    // ------------------------------------------------------------------ property window (E5)

    /// <summary>
    /// Opens the floating property window for the current selection (P detail click / double-click).
    /// The dialog is chosen by origin type: Road → Road Edge Properties (its "Edit Signs" opens
    /// Signs Properties), Prefab → Prefab Edge Properties, Model → Model page, other → placeholder.
    /// </summary>
    public bool OpenPropertyEditor(out string message) {
        message = "properties: select an origin first";
        if (Document == null || SelectedOrigin is not uint originIndex) {
            SetStatus(message, false);
            return false;
        }

        Origin? origin = Document.GetOrigin(originIndex);
        bool opened;
        if (origin is MbdFile.Road) {
            opened = _roadEditor?.OpenForSelection(Document, originIndex, out message) == true;
        } else if (origin is MbdFile.Prefab) {
            opened = _prefabEditor?.OpenForSelection(Document, originIndex, out message) == true;
        } else if (origin is MbdFile.BusStop) {
            opened = _busStopEditor?.OpenForSelection(Document, originIndex, out message) == true;
        } else if (origin is MbdFile.City) {
            opened = _cityEditor?.OpenForSelection(Document, originIndex, out message) == true;
        } else if (origin is MbdFile.Building) {
            opened = _buildingEditor?.OpenForSelection(Document, originIndex, out message) == true;
        } else if (origin is MbdFile.Mover) {
            opened = _moverEditor?.OpenForSelection(Document, originIndex, out message) == true;
        } else if (origin is MbdFile.MissionModel) {
            opened = _missionModelEditor?.OpenForSelection(Document, originIndex, out message) == true;
        } else {
            opened = _propertyEditor?.OpenForSelection(Document, originIndex, out message) == true;
        }

        if (opened) {
            // The detail page is open; the next plain click must go back to normal select/drag.
            DetailMode = false;
        }

        SetStatus(message, opened);
        return opened;
    }

    /// <summary>Closes every open property window without modifying the document (Esc/Cancel).</summary>
    public bool CancelPropertyEditor() {
        bool any = _propertyEditor?.Cancel() == true;
        any |= _roadEditor?.Cancel() == true;
        any |= _prefabEditor?.Cancel() == true;
        any |= _signEditor?.Cancel() == true;
        any |= _busStopEditor?.Cancel() == true;
        any |= _cityEditor?.Cancel() == true;
        any |= _buildingEditor?.Cancel() == true;
        any |= _moverEditor?.Cancel() == true;
        any |= _missionModelEditor?.Cancel() == true;
        return any;
    }

    /// <summary>
    /// P toggles "detail mode": while armed, clicking a node selects it and opens its detail page.
    /// P again (or Esc, or opening the page) returns to normal select/drag editing.
    /// </summary>
    public bool ToggleDetailMode(out string message) {
        if (AnyPropertyWindowOpen) {
            CancelPropertyEditor();
            DetailMode = false;
            message = "editor: detail page closed, detail mode off";
            SetStatus(message, true);
            return false;
        }

        DetailMode = !DetailMode;
        message = DetailMode
            ? "editor: detail mode ON — click a node to open its details (P/Esc to exit)"
            : "editor: detail mode off";
        SetStatus(message, true);
        return DetailMode;
    }

    /// <summary>
    /// Detail-mode click: picks the node under the cursor, selects it and opens its detail page.
    /// Keeps detail mode armed when nothing was hit, so the user can simply click again.
    /// </summary>
    public bool OpenDetailAtScreen(Vector2 screenPosition, out string message) {
        if (!DetailMode) {
            message = "editor: detail mode is off (press P)";
            SetStatus(message, false);
            return false;
        }

        if (!TrySelectScreen(screenPosition, out string selectMessage)) {
            message = selectMessage;
            return false;
        }

        return OpenPropertyEditor(out message);
    }

    /// <summary>Disarms detail mode without touching the selection (Esc / after opening a page).</summary>
    public void ExitDetailMode() {
        if (!DetailMode) {
            return;
        }

        DetailMode = false;
        SetStatus("editor: detail mode off", true);
    }

    /// <summary>Moves the already-spawned node of an edited origin (no full chunk reload in E3).</summary>
    public void RefreshOriginVisual(uint originIndex) {
        if (Document == null || !_spawnedNodes.TryGetValue(originIndex, out Node3D? node)
            || !GodotObject.IsInstanceValid(node)
            || !Document.TryGetOriginAnchorNode(originIndex, out uint anchorNode)) {
            return;
        }

        Origin? origin = Document.GetOrigin(originIndex);
        if (origin is MbdFile.Mover) {
            return; // movers are driven by their own path animation
        }

        Vector3 target;
        if (origin is MbdFile.CutPlane cutPlane) {
            Vec3 p1 = Document.GetNodePosition(cutPlane.index1);
            Vec3 p2 = Document.GetNodePosition(cutPlane.index2);
            target = FsVec.ToGodot(new Vec3((p1.x + p2.x) * 0.5f, (p1.y + p2.y) * 0.5f, (p1.z + p2.z) * 0.5f));
        } else {
            target = FsVec.ToGodot(Document.GetNodePosition(anchorNode));
        }

        node.GlobalPosition = target;
    }

    // ------------------------------------------------------------------ streaming (E4b)

    /// <summary>
    /// Visible ground radius for the fixed top-down camera:
    /// <c>sqrt((h·tan(fov/2))² + (h·tan(fov/2)·aspect)²)</c>.
    /// </summary>
    public static float ComputeViewRadius(float cameraHeight, float fovDegrees, float aspect) {
        float halfHeight = MathF.Max(cameraHeight, 1f) * MathF.Tan(Mathf.DegToRad(fovDegrees) * 0.5f);
        float halfWidth = halfHeight * MathF.Max(aspect, 0.1f);
        return MathF.Sqrt(halfHeight * halfHeight + halfWidth * halfWidth);
    }

    /// <summary>
    /// Recomputes the streaming radii from the current camera (height = V7 formula) and pushes them
    /// into <see cref="WorldChunkManager"/>; the caller/manager then streams around the camera XZ.
    /// </summary>
    public void UpdateStreamingRadius(bool force = false) {
        if (LoadWholeMap || _manager == null || EditorCamera == null) {
            return;
        }

        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        float aspect = viewport.Y > 0f ? viewport.X / viewport.Y : 16f / 9f;
        float viewRadius = ComputeViewRadius(EditorCamera.CameraHeight, EditorCamera.Fov, aspect);
        float loadRadius = Mathf.Clamp(viewRadius * 1.15f, 256f, 4096f);
        float unloadRadius = loadRadius * 1.6f;
        if (!force
            && MathF.Abs(loadRadius - CurrentLoadRadius) < MathF.Max(8f, CurrentLoadRadius * 0.08f)) {
            CurrentViewRadius = viewRadius;
            return;
        }

        CurrentViewRadius = viewRadius;
        CurrentLoadRadius = loadRadius;
        CurrentUnloadRadius = unloadRadius;
        _manager.LoadRadius = loadRadius;
        _manager.UnloadRadius = unloadRadius;
        _manager.SetStreamingCamera(EditorCamera);
        _manager.UpdateStreaming(EditorCamera.GlobalPosition);
    }

    /// <summary>
    /// Rebuilds the pin layer only when the camera moved/zoomed past a threshold (or forced).
    /// Pins are filtered to the streaming radius; the selected pin is always kept visible.
    /// </summary>
    public void RefreshPins(bool force = false) {
        if (_pins == null || Document == null || EditorCamera == null) {
            return;
        }

        Vector3 center = EditorCamera.GlobalPosition;
        float radius = PinRadiusOverride
                       ?? (LoadWholeMap ? 0f : MathF.Max(CurrentLoadRadius * 1.05f, 128f));
        bool moved = _lastPinCenter is not Vector3 lastCenter
                     || (center - lastCenter).LengthSquared() > 50f * 50f;
        bool radiusChanged = MathF.Abs(radius - _lastPinRadius)
                             > MathF.Max(16f, MathF.Abs(_lastPinRadius) * 0.2f);
        if (!force && !moved && !radiusChanged) {
            return;
        }

        _pins.BuildRadius = radius;
        _pins.Build(Document, center);
        _pins.RebuildScale(EditorCamera);
        if (SelectedPin is EditorPin selected) {
            _pins.EnsurePin(selected);
        }

        _pins.SetSelected(SelectedPin);
        _lastPinCenter = center;
        _lastPinRadius = radius;
    }

    /// <summary>Streams around a world XZ position and waits until loading settles (self-test).</summary>
    public async Task<bool> StreamToAsync(Vector3 xz, float timeoutSeconds = 60f) {
        if (EditorCamera == null || _manager == null) {
            return false;
        }

        EditorCamera.SetTopDownXz(new Vector3(xz.X, 0f, xz.Z));
        UpdateStreamingRadius(force: true);
        _manager.UpdateStreaming(EditorCamera.GlobalPosition);
        bool settled = await WaitForStreamingSettledAsync(timeoutSeconds);
        BuildSpawnedNodeMap();
        RefreshPins(force: true);
        UpdateHud();
        return settled;
    }

    /// <summary>Waits until chunk/origin counts stop changing for a few frames (async loads finish).</summary>
    public async Task<bool> WaitForStreamingSettledAsync(float timeoutSeconds = 60f, int stableFrames = 20) {
        if (_manager == null) {
            return false;
        }

        int generation = _generation;
        double deadline = Time.GetTicksMsec() / 1000.0 + timeoutSeconds;
        int lastChunks = -1;
        int lastOrigins = -1;
        int stable = 0;
        while (true) {
            if (generation != _generation) {
                return false;
            }

            int chunks = _manager.LoadedChunkCount;
            int origins = _manager.LoadedOriginCount;
            if (chunks == lastChunks && origins == lastOrigins) {
                stable++;
                if (stable >= stableFrames) {
                    return true;
                }
            } else {
                stable = 0;
                lastChunks = chunks;
                lastOrigins = origins;
            }

            if (Time.GetTicksMsec() / 1000.0 > deadline) {
                SetStatus($"editor: streaming settle timeout ({chunks}/{_manager.TotalChunkCount} chunks)", false);
                return false;
            }

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    /// <summary>Number of live Node3D instances spawned for a mover origin (0 or 1 expected).</summary>
    public int CountSpawnedMoverInstances(uint originIndex) {
        if (originIndex > int.MaxValue) {
            return 0;
        }

        int count = 0;
        string prefix = $"mover_{originIndex}_";
        foreach (Node node in GetTree().GetNodesInGroup(MoverOriginHandler.MoverGroup)) {
            if (GodotObject.IsInstanceValid(node) && node.Name.ToString().StartsWith(prefix, StringComparison.Ordinal)) {
                count++;
            }
        }

        return count;
    }

    /// <summary>Total live mover instances (diagnostics).</summary>
    public int SpawnedMoverInstanceTotal => GetTree().GetNodesInGroup(MoverOriginHandler.MoverGroup).Count;

    // ------------------------------------------------------------------ pins / visuals

    /// <summary>
    /// Rebuilds the coloured pin layer from the open document (E4a/E4b). Called after the chunk view
    /// is ready and after structural edits; streaming filters the set to the camera radius.
    /// </summary>
    public void RebuildPins() {
        if (_pins == null || Document == null || EditorCamera == null) {
            return;
        }

        RefreshPins(force: true);
        _lastPinHeight = EditorCamera.CameraHeight;
    }

    void RefreshSelectionVisual() {
        if (_overlay == null) {
            return;
        }

        if (Document == null || SelectedOrigin is not uint originIndex
            || !Document.TryGetOriginCenter(originIndex, out Vec3 center)) {
            _overlay.Clear();
            UpdateHud();
            return;
        }

        Origin? origin = Document.GetOrigin(originIndex);
        bool hasBounds = Document.TryGetOriginBounds(originIndex, out Vec3 min, out Vec3 max);
        _overlay.Show(originIndex, origin!, center, hasBounds, min, max);
        UpdateHud();
    }

    // ------------------------------------------------------------------ HUD

    public void SetStatus(string message, bool ok) {
        LastMessage = message;
        LastOperationFailed = !ok;
        if (!ok) {
            GD.PushWarning($"[map-editor] {message}");
        } else {
            GD.Print($"[map-editor] {message}");
        }

        UpdateHud();
    }

    public void UpdateHud() {
        if (Hud == null) {
            return;
        }

        var builder = new System.Text.StringBuilder();
        builder.Append("MapEditor  map=").Append(Document == null ? "<none>" : CurrentMapPath);
        if (Document == null) {
            builder.Append("\nstatus: ").Append(LastMessage.Length > 0 ? LastMessage : "no map");
            Hud.Text = builder.ToString();
            return;
        }

        builder.Append("  origins=").Append(Document.OriginCount)
            .Append("  nodes=").Append(Document.NodeCount)
            .Append("  spawned=").Append(_spawnedNodes.Count)
            .Append("  chunks=").Append(_manager?.LoadedChunkCount ?? 0)
            .Append('/').Append(_manager?.TotalChunkCount ?? 0)
            .Append(Document.IsDirty ? "  dirty=yes" : "  dirty=no")
            .Append(Document.CanUndo ? "  undo=yes" : "  undo=no")
            .Append(Document.CanRedo ? "  redo=yes" : "  redo=no")
            .Append('\n');

        if (Document.Tail != null) {
            MbdTailBlock tail = Document.Tail;
            builder.Append("Tail  start=(")
                .Append(tail.RunMapStart.x.ToString("F2")).Append(", ")
                .Append(tail.RunMapStart.y.ToString("F2")).Append(", ")
                .Append(tail.RunMapStart.z.ToString("F2"))
                .Append(")  camera=(")
                .Append(tail.EditorCamera.x.ToString("F2")).Append(", ")
                .Append(tail.EditorCamera.y.ToString("F2")).Append(", ")
                .Append(tail.EditorCamera.z.ToString("F2"))
                .Append(")  v7=").Append(tail.CameraParam.ToString("F6"))
                .Append("  marker=").Append(tail.HasValidMarker ? "ok" : tail.Marker)
                .Append('\n');
        } else {
            builder.Append("Tail  <none>\n");
        }

        if (SelectedOrigin is uint originIndex && Document.GetOrigin(originIndex) is Origin origin) {
            builder.Append("Selected  origin #").Append(originIndex)
                .Append("  ").Append(origin.nodeType);
            if (SelectedNode is uint nodeIndex) {
                Vec3 position = Document.GetNodePosition(nodeIndex);
                builder.Append("  node #").Append(nodeIndex)
                    .Append("  pos=(").Append(position.x.ToString("F2")).Append(", ")
                    .Append(position.y.ToString("F2")).Append(", ")
                    .Append(position.z.ToString("F2")).Append(')');
            }

            builder.Append('\n');
        } else {
            builder.Append("Selected  <none>\n");
        }

        builder.Append("grid=").Append(GridStep.ToString("F2")).Append("m")
            .Append("  mode=").Append(LoadWholeMap ? "load-all" : "streaming");
        if (EditorCamera != null) {
            builder.Append("  camera=top-down xz=(").Append(EditorCamera.GlobalPosition.X.ToString("F1"))
                .Append(", ").Append(EditorCamera.GlobalPosition.Z.ToString("F1"))
                .Append(")  v7=").Append(EditorCamera.V7.ToString("F5"))
                .Append(" height=").Append(EditorCamera.CameraHeight.ToString("F1")).Append("m")
                .Append("  loadR=").Append(CurrentLoadRadius.ToString("F0"))
                .Append("  viewR=").Append(CurrentViewRadius.ToString("F0"));
        }

        if (_pins != null) {
            builder.Append("  pins=").Append(_pins.TotalPinCount)
                .Append(" (in=").Append(_pins.PinCountByTexture(EditorPins.NodeOriginTexture))
                .Append(" all=").Append(_pins.PinCountByTexture(EditorPins.NodeTexture))
                .Append(" sign=").Append(_pins.PinCountByTexture(EditorPins.SignTexture))
                .Append(" cut=").Append(_pins.PinCountByTexture(EditorPins.CutPlaneTexture))
                .Append(" stop=").Append(_pins.PinCountByTexture(EditorPins.BusStopTexture)).Append(')');
        }

        builder.Append('\n');

        if (SelectedPin is EditorPin pin) {
            builder.Append("SelectedPin  ").Append(pin).Append('\n');
        }

        builder.Append("keys: LMB select pin/drag · P detail mode · RMB pan · wheel/PgUp/PgDn zoom (V7) · arrows nudge (Shift fine) · ")
            .Append("S tail-start · C tail-camera · V goto-camera · Ctrl+S save · Ctrl+Z/Y undo/redo · R reload · Esc clear\n");

        if (LastMessage.Length > 0) {
            builder.Append(LastOperationFailed ? "ERROR: " : "status: ").Append(LastMessage);
        }

        Hud.Text = builder.ToString();
        Hud.Modulate = LastOperationFailed ? new Color(1f, 0.55f, 0.45f) : Colors.White;

        if (_bottomHud != null) {
            Vector3 coordinate = SelectedPin?.Position
                                 ?? EditorCamera?.GlobalPosition
                                 ?? Vector3.Zero;
            _bottomHud.Refresh(new Vector3(coordinate.X, 0f, coordinate.Z), LastMessage, EditMode,
                CurrentItemType, GridStep);
            _bottomHud.SetStatus(LastMessage);
        }
    }

    // ------------------------------------------------------------------ input

    public override void _UnhandledInput(InputEvent @event) {
        if (Document == null) {
            return;
        }

        if (ConsoleInputLock.Active || DebugConsole.Instance?.IsOpen == true) {
            return;
        }

        if (@event is InputEventMouseButton mouseButton) {
            HandleMouseButton(mouseButton);
            return;
        }

        if (@event is InputEventMouseMotion motion && _dragActive) {
            UpdateDrag(motion.Position);
            GetViewport().SetInputAsHandled();
            return;
        }

        if (@event is InputEventKey key && key.Pressed && !key.Echo) {
            HandleKey(key);
        }
    }

    void HandleMouseButton(InputEventMouseButton button) {
        if (button.ButtonIndex != MouseButton.Left) {
            return;
        }

        // Detail mode (P): a single click on a node opens its detail page instead of dragging.
        if (button.Pressed && DetailMode) {
            OpenDetailAtScreen(button.Position, out _);
            return;
        }

        if (button.Pressed && button.DoubleClick) {
            // Double-clicking a Model pin opens the property dialog (original editor item properties).
            if (TrySelectPinScreen(button.Position, out _)
                && SelectedOrigin is uint doubleClicked
                && Document?.GetOrigin(doubleClicked) is MbdFile.Model) {
                OpenPropertyEditor(out _);
            }

            return;
        }

        if (button.Pressed) {
            if (TrySelectScreen(button.Position, out _)) {
                BeginDrag(button.Position);
            }
        } else {
            EndDrag();
        }
    }

    public void BeginDrag(Vector2 screenPosition) {
        if (Document == null || EditorCamera == null || SelectedOrigin is not uint originIndex
            || !Document.TryGetOriginAnchorNode(originIndex, out uint nodeIndex)) {
            return;
        }

        if (!TryGroundPoint(screenPosition, Document.GetNodePosition(nodeIndex).y, out Vector3 hit)) {
            return;
        }

        _dragActive = true;
        _dragOriginIndex = originIndex;
        _dragNodeIndex = nodeIndex;
        _dragNodeStart = Document.GetNodePosition(nodeIndex);
        _dragAnchorHit = hit;
        Document.BeginTransient();
    }

    public void UpdateDrag(Vector2 screenPosition) {
        if (!_dragActive || Document == null || EditorCamera == null) {
            return;
        }

        if (!TryGroundPoint(screenPosition, _dragNodeStart.y, out Vector3 hit)) {
            return;
        }

        Vector3 rawDelta = hit - _dragAnchorHit;
        Vec3 current = Document.GetNodePosition(_dragNodeIndex);
        var desired = new Vec3(
            Snap(_dragNodeStart.x + rawDelta.X, GridStep),
            _dragNodeStart.y,
            Snap(_dragNodeStart.z + rawDelta.Z, GridStep));
        var delta = new Vec3(desired.x - current.x, desired.y - current.y, desired.z - current.z);
        if (MathF.Abs(delta.x) < 1e-5f && MathF.Abs(delta.y) < 1e-5f && MathF.Abs(delta.z) < 1e-5f) {
            return;
        }

        Document.TranslateOrigin(_dragOriginIndex, delta);
        RefreshOriginVisual(_dragOriginIndex);
        RefreshSelectionVisual();
    }

    public void EndDrag() {
        if (!_dragActive) {
            return;
        }

        _dragActive = false;
        Document?.CommitTransient();
        UpdateHud();
    }

    bool TryGroundPoint(Vector2 screenPosition, float planeY, out Vector3 point) {
        point = Vector3.Zero;
        if (EditorCamera == null) {
            return false;
        }

        Vector3 from = EditorCamera.ProjectRayOrigin(screenPosition);
        Vector3 direction = EditorCamera.ProjectRayNormal(screenPosition);
        if (Mathf.Abs(direction.Y) < 1e-6f) {
            return false;
        }

        float distance = (planeY - from.Y) / direction.Y;
        if (distance <= 0f) {
            return false;
        }

        point = from + direction * distance;
        return true;
    }

    void HandleKey(InputEventKey key) {
        bool ctrl = key.CtrlPressed || key.MetaPressed;
        bool shift = key.ShiftPressed;
        switch (key.Keycode) {
            case Key.Escape:
                if (AnyPropertyWindowOpen) {
                    CancelPropertyEditor();
                    DetailMode = false;
                    UpdateHud();
                } else if (DetailMode) {
                    ExitDetailMode();
                } else {
                    ClearSelection();
                }

                break;
            case Key.P when !ctrl:
                ToggleDetailMode(out _);
                break;
            case Key.Left:
                NudgeSelected(Vector3.Left, shift, out _);
                break;
            case Key.Right:
                NudgeSelected(Vector3.Right, shift, out _);
                break;
            case Key.Up:
                NudgeSelected(Vector3.Forward, shift, out _);
                break;
            case Key.Down:
                NudgeSelected(Vector3.Back, shift, out _);
                break;
            case Key.S when !ctrl:
                SetStartPositionFromSelection(out _);
                break;
            case Key.C when !ctrl:
                SetEditorCameraFromViewport(out _);
                break;
            case Key.V when !ctrl:
                ApplyTailCameraToViewport(out _);
                break;
            case Key.R when !ctrl:
                ReloadMap(out _);
                break;
            case Key.S when ctrl:
                SaveMap(out _);
                break;
            case Key.Z when ctrl && !shift:
                Undo(out _);
                break;
            case Key.Z when ctrl && shift:
            case Key.Y when ctrl:
                Redo(out _);
                break;
            default:
                return;
        }

        GetViewport().SetInputAsHandled();
    }

    public override void _Process(double delta) {
        UpdateStreamingRadius();
        RefreshPins();

        // Keep the pin quads at a constant on-screen size while zooming (V7 only re-scales on change).
        if (EditorCamera != null && _pins != null) {
            float height = EditorCamera.CameraHeight;
            if (MathF.Abs(height - _lastPinHeight) > 0.02f
                || MathF.Abs(_pins.PinWorldSize - 0f) < float.Epsilon) {
                _pins.RebuildScale(EditorCamera);
                _lastPinHeight = height;
            }
        }

        UpdateHud();
    }

    static float Snap(float value, float step) =>
        step <= 0f ? value : MathF.Round(value / step) * step;

    static string NameFromPath(string path) {
        if (string.IsNullOrEmpty(path)) {
            return DefaultMapName;
        }

        int slash = path.LastIndexOf('/');
        string name = slash >= 0 ? path[(slash + 1)..] : path;
        return name.EndsWith(".mbd", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

}

/// <summary>
/// Thin <see cref="IMapEditorConsoleHost"/> adapter over <see cref="MapEditorController"/>, registered by
/// the editor scene through <c>DebugConsole.RegisterMapEditorHost</c>.
/// </summary>
public sealed class MapEditorConsoleHost : IMapEditorConsoleHost {
    readonly MapEditorController _controller;

    public MapEditorConsoleHost(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public string CurrentMap => _controller.CurrentMapPath;

    public bool IsDirty => _controller.Document?.IsDirty == true;

    public bool EnterEditor(string mapArgument, out string message) =>
        _controller.ConsoleEnterEditor(mapArgument, out message);

    public bool SaveMap(out string message) => _controller.SaveMap(out message);

    public bool ReloadMap(out string message) => _controller.ReloadMap(out message);

    public bool SelectOrigin(uint originIndex, out string message) =>
        _controller.SelectOrigin(originIndex, out message);

    public bool SetStartPositionFromSelection(out string message) =>
        _controller.SetStartPositionFromSelection(out message);

    public bool SetEditorCameraFromViewport(out string message) =>
        _controller.SetEditorCameraFromViewport(out message);

    public bool Undo(out string message) => _controller.Undo(out message);

    public bool Redo(out string message) => _controller.Redo(out message);

    public string DescribeState() => _controller.DescribeState();
}
