using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BusDriver.ConsoleHosts;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using BusDriver.World;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Dev scene for the map editor (E4b): default map is <c>bus1</c> with view-distance streaming,
/// nudge/drag it, write the 40 B tail start/camera fields, undo/redo and save atomically to the user
/// map directory. Also registers the <c>edit</c>/<c>editor</c> console entry points.
///
/// <para><b>环境变量</b></para>
/// <list type="bullet">
/// <item><c>BUSDRIVER_EDITOR_MAP</c> — 地图名/路径，默认 <c>bus1</c>（流式）；<c>test-default</c> 用于编辑闭环
///   （也接受 <c>/map/bus1.mbd</c>；用户目录里保存的 <c>BUSDRIVER_EDITOR_HOME/map/*.mbd</c> 可直接打开）。</item>
/// <item><c>BUSDRIVER_EDITOR_HOME</c> — 用户地图根目录（保存到 <c>{HOME}/map</c>）；自检未设置时自动指向临时目录。</item>
/// <item><c>BUSDRIVER_EDITOR_LOAD_ALL</c> — <c>1</c> 才一次性加载全图；默认按可见地距流式加载。</item>
/// <item><c>BUSDRIVER_EDITOR_SELFTEST=1</c> — 无头自检：打开 → 断言计数/尾块 → 拾取 Model → 移动节点 →
///   改起点/相机 → 保存到临时目录 → 重读一致 → 撤销回滚 → 控制台 <c>editor</c>/<c>edit</c> 委托 →
///   输出 <c>MapEditorTest PASS/FAIL</c> 并以 0/1 退出。</item>
/// <item><c>BUSDRIVER_EDITOR_CAPTURE=&lt;png&gt;</c> — 非 headless 截图后退出（默认第 60 帧；<c>_FRAMES</c> 可调）。</item>
/// <item><c>BUSDRIVER_EDITOR_OPEN_PROPERTIES=1</c> — 截图前打开属性窗口（E5 截图用）。</item>
/// <item><c>BUSDRIVER_EDITOR_CAMERA_POS</c>/<c>_TARGET</c> — 固定相机位姿（<c>x,y,z</c>，截屏复现用）。</item>
/// </list>
/// </summary>
public partial class MapEditorTestScene : Node3D {
    public const string SelfTestEnv = "BUSDRIVER_EDITOR_SELFTEST";
    public const string CaptureEnv = "BUSDRIVER_EDITOR_CAPTURE";
    public const string CaptureFramesEnv = "BUSDRIVER_EDITOR_CAPTURE_FRAMES";
    public const string CameraPosEnv = "BUSDRIVER_EDITOR_CAMERA_POS";
    public const string CameraTargetEnv = "BUSDRIVER_EDITOR_CAMERA_TARGET";
    public const string HomeEnv = "BUSDRIVER_EDITOR_HOME";
    public const string ConsoleHomeEnv = "BUSDRIVER_CONSOLE_HOME";
    public const string SelectEnv = "BUSDRIVER_EDITOR_SELECT";
    public const string V7Env = "BUSDRIVER_EDITOR_V7";
    public const string OpenPropertiesEnv = "BUSDRIVER_EDITOR_OPEN_PROPERTIES";
    public const string OpenSignsEnv = "BUSDRIVER_EDITOR_OPEN_SIGNS";

    /// <summary>Open a type-specific page for a screenshot: busstop|city|building|mover|missionmodel.</summary>
    public const string OpenPageEnv = "BUSDRIVER_EDITOR_OPEN_PAGE";

    MapEditorController _controller = null!;
    EditorCamera _camera = null!;
    Label _hud = null!;
    MapEditorConsoleHost _consoleHost = null!;
    string _selfTestHome = "";
    int _checks;
    int _failures;

    public override async void _Ready() {
        try {
            await ReadyAsync();
        } catch (Exception e) {
            GD.PushError($"MapEditorTest: setup failed: {e}");
            GD.Print($"MapEditorTest FAIL (setup: {e.GetType().Name}: {e.Message})");
            GetTree().Quit(2);
        }
    }

    async Task ReadyAsync() {
        bool selfTest = GetEnvFlag(SelfTestEnv);
        if (selfTest) {
            PrepareIsolatedHome();
        }

        BuildScene();

        _controller.OpenDefaultMap();
        bool ready = await _controller.WaitForMapReadyAsync(selfTest ? 120f : 180f);
        if (!ready) {
            GD.Print("MapEditorTest FAIL (map not ready)");
            GetTree().Quit(1);
            return;
        }

        _controller.UpdateHud();

        if (selfTest) {
            // E4b: the self-test starts on the default map (bus1, streaming) with the tail camera;
            // the edit/save phase opens test-default itself.
            bool passed = await RunSelfTestAsync();
            GD.Print(passed ? "MapEditorTest PASS" : "MapEditorTest FAIL");
            GetTree().Quit(passed ? 0 : 1);
            return;
        }

        FocusDefaultView();
        _controller.UpdateHud();

        if (System.Environment.GetEnvironmentVariable(OpenPropertiesEnv) == "1") {
            bool opened = _controller.OpenPropertyEditor(out string propertyMessage);
            GD.Print($"[map-editor] capture open property window: {opened} ({propertyMessage})");
        }

        if (System.Environment.GetEnvironmentVariable(OpenSignsEnv) == "1") {
            Button? editSigns = _controller.RoadEditor?.Window?.GetButton("Edit Signs");
            editSigns?.EmitSignal(BaseButton.SignalName.Pressed);
            GD.Print($"[map-editor] capture open signs dialog: {_controller.SignEditor?.IsOpen == true}");
        }

        string? openPage = System.Environment.GetEnvironmentVariable(OpenPageEnv);
        if (!string.IsNullOrEmpty(openPage)) {
            IMapEditorDocument? doc = _controller.Document;
            uint pageOrigin = uint.MaxValue;
            if (doc != null) {
                for (uint i = 0; i < doc.OriginCount; i++) {
                    Origin? candidate = doc.GetOrigin(i);
                    bool match = openPage switch {
                        "busstop" => candidate is MbdFile.BusStop,
                        "city" => candidate is MbdFile.City,
                        "building" => candidate is MbdFile.Building,
                        "mover" => candidate is MbdFile.Mover,
                        "missionmodel" => candidate is MbdFile.MissionModel,
                        _ => false,
                    };
                    if (match) {
                        pageOrigin = i;
                        break;
                    }
                }
            }

            if (pageOrigin != uint.MaxValue) {
                _controller.SelectOrigin(pageOrigin, out _);
                bool opened = _controller.OpenPropertyEditor(out string pageMessage);
                GD.Print($"[map-editor] capture open page '{openPage}' at origin {pageOrigin}: {opened} ({pageMessage})");
            } else {
                GD.Print($"[map-editor] capture open page '{openPage}': no matching origin");
            }
        }

        string? capturePath = System.Environment.GetEnvironmentVariable(CaptureEnv);
        if (!string.IsNullOrWhiteSpace(capturePath)) {
            await CaptureAsync(capturePath.Trim());
        }
    }

    public override void _ExitTree() {
        if (_consoleHost != null) {
            DebugConsole.Instance?.UnregisterMapEditorHost(_consoleHost);
        }
    }

    // ------------------------------------------------------------------ scene setup

    void BuildScene() {
        // The property dialog is an embedded subwindow so it renders inside the main viewport
        // (screenshot + headless runs see it exactly like the original modal dialog).
        GetTree().Root.GuiEmbedSubwindows = true;

        AddChild(OutdoorSceneLighting.CreateSun());
        AddChild(OutdoorSceneLighting.CreateWorldEnvironment());

        _camera = new EditorCamera { Name = "EditorCamera" };
        AddChild(_camera);

        _hud = new Label {
            Name = "Hud",
            OffsetLeft = 12f,
            OffsetTop = 12f,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _hud.AddThemeFontSizeOverride("font_size", 14);
        _hud.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.9f));
        _hud.AddThemeConstantOverride("outline_size", 4);
        AddChild(_hud);

        _controller = new MapEditorController { Name = "MapEditor" };
        AddChild(_controller);

        var mapRoot = new Node3D { Name = "MapRoot" };
        _controller.AddChild(mapRoot);

        _controller.Initialize(_camera, mapRoot, _hud);

        _consoleHost = new MapEditorConsoleHost(_controller);
        DebugConsole.Instance?.RegisterMapEditorHost(_consoleHost);
    }

    /// <summary>Self-test isolation: never write Documents/Bus Driver (editor saves + console config).</summary>
    void PrepareIsolatedHome() {
        _selfTestHome = System.Environment.GetEnvironmentVariable(HomeEnv) ?? "";
        if (string.IsNullOrWhiteSpace(_selfTestHome)) {
            _selfTestHome = Path.Combine(Path.GetTempPath(), "busdriver-editor-selftest-" + Guid.NewGuid().ToString("N"));
            System.Environment.SetEnvironmentVariable(HomeEnv, _selfTestHome);
        }

        if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(ConsoleHomeEnv))) {
            string consoleHome = Path.Combine(_selfTestHome, "console-home");
            System.Environment.SetEnvironmentVariable(ConsoleHomeEnv, consoleHome);
        }

        Directory.CreateDirectory(Path.Combine(_selfTestHome, "map"));
        GD.Print($"[map-editor] selftest home: {_selfTestHome}");
    }

    /// <summary>
    /// Frames the top-down view for interactive use/capture. By default the camera keeps the map's
    /// saved (tail) XZ + V7 — which for the default bus1 map is the original editor view. Env overrides:
    /// <c>BUSDRIVER_EDITOR_V7</c>, <c>BUSDRIVER_EDITOR_CAMERA_POS</c>/<c>_TARGET</c> (XZ only) and
    /// <c>BUSDRIVER_EDITOR_SELECT</c> (centre on that origin).
    /// </summary>
    void FocusDefaultView() {
        IMapEditorDocument? document = _controller.Document;
        if (document == null || document.OriginCount == 0 || _controller.EditorCamera == null) {
            return;
        }

        uint originIndex = 0;
        bool selectOverride = false;
        string? selectEnv = System.Environment.GetEnvironmentVariable(SelectEnv);
        if (!string.IsNullOrWhiteSpace(selectEnv) && uint.TryParse(selectEnv.Trim(), out uint requested)) {
            originIndex = requested;
            selectOverride = true;
        }

        Vector3 xz = _camera.GlobalPosition;
        if (TryParseVec3(System.Environment.GetEnvironmentVariable(CameraPosEnv), out Vector3 envPosition)) {
            xz = envPosition;
        }

        if (TryParseVec3(System.Environment.GetEnvironmentVariable(CameraTargetEnv), out Vector3 envTarget)) {
            xz = envTarget;
        } else if (selectOverride && TryGetDocumentCenter(document, originIndex, out Vector3 center)) {
            xz = center;
        }

        _camera.SetTopDownXz(new Vector3(xz.X, 0f, xz.Z));

        string? v7Text = System.Environment.GetEnvironmentVariable(V7Env);
        if (!string.IsNullOrWhiteSpace(v7Text)
            && float.TryParse(v7Text.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float v7)) {
            _camera.SetV7(v7);
        }

        _controller.UpdateStreamingRadius(force: true);
        _controller.RebuildPins();
        if (selectOverride) {
            _controller.SelectOrigin(originIndex, out _);
        }
    }

    static bool TryGetDocumentCenter(IMapEditorDocument document, uint originIndex, out Vector3 center) {
        center = Vector3.Zero;
        if (originIndex >= document.OriginCount || !document.TryGetOriginCenter(originIndex, out Vec3 coreCenter)) {
            return false;
        }

        center = FsVec.ToGodot(coreCenter);
        return true;
    }

    static bool TryParseVec3(string? text, out Vector3 value) {
        value = Vector3.Zero;
        if (string.IsNullOrWhiteSpace(text)) {
            return false;
        }

        string[] parts = text.Split(',');
        if (parts.Length != 3
            || !float.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2].Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float z)) {
            return false;
        }

        value = new Vector3(x, y, z);
        return true;
    }

    // ------------------------------------------------------------------ self-test

    async Task<bool> RunSelfTestAsync() {
        _checks = 0;
        _failures = 0;
        GD.Print("=== MapEditorTest (E4b: default bus1 streaming + mover + E4a editor) ===");

        await RunStreamingChecksAsync();
        await RunEditChecksAsync();

        GD.Print(_failures == 0
            ? $"MapEditorTest: PASS ({_checks} checks)"
            : $"MapEditorTest: FAIL ({_failures}/{_checks} checks)");
        return _failures == 0;
    }

    /// <summary>
    /// E4b phase A: default bus1 in streaming mode — initial chunk window, view-distance load radius,
    /// pin filtering and the mover whole-route (multi-chunk) load/unload behaviour.
    /// </summary>
    async Task RunStreamingChecksAsync() {
        GD.Print("=== E4b: default bus1 streaming / mover ===");
        IMapEditorDocument? document = _controller.Document;
        bool isBus1 = _controller.CurrentMapPath.EndsWith("/bus1.mbd", StringComparison.Ordinal);
        Check(isBus1, $"default map = bus1 ({_controller.CurrentMapPath})");
        if (document == null || !isBus1) {
            GD.Print("[map-editor] streaming checks skipped (not bus1)");
            return;
        }

        Check(!_controller.LoadWholeMap, "default is streaming (BUSDRIVER_EDITOR_LOAD_ALL!=1)");
        Check(_controller.StreamingActive, "streaming manager active");

        Check(await _controller.WaitForStreamingSettledAsync(120f), "initial streaming settles");
        int initialLoaded = _controller.LoadedChunkCount;
        int total = _controller.TotalChunkCount;
        int initialPins = _controller.VisiblePinCount;
        int fullPins = (int)document.OriginCount + (int)document.NodeCount;
        Vector3 initialCamera = _camera.GlobalPosition;
        GD.Print($"[map-editor] bus1 initial: chunks={initialLoaded}/{total} pins={initialPins}/{fullPins} " +
                 $"loadR={_controller.CurrentLoadRadius:F0} viewR={_controller.CurrentViewRadius:F0} " +
                 $"cam=({initialCamera.X:F0},{initialCamera.Z:F0}) v7={_camera.V7:F4}");
        Check(initialLoaded > 0, "initial chunks loaded > 0");
        Check(initialLoaded < total, $"initial chunks < total ({initialLoaded} < {total})");
        Check(total > 1, "bus1 has multiple chunks");
        Check(initialPins > 0, "initial visible pins > 0");
        Check(initialPins < fullPins / 4, $"pins filtered ({initialPins} < {fullPins / 4} = full/4)");

        Vector2 viewport = _camera.GetViewport().GetVisibleRect().Size;
        float aspect = viewport.Y > 0f ? viewport.X / viewport.Y : 16f / 9f;
        float expectedLoad = Mathf.Clamp(
            MapEditorController.ComputeViewRadius(_camera.CameraHeight, _camera.Fov, aspect) * 1.15f,
            256f, 4096f);
        Check(Mathf.Abs(_controller.CurrentLoadRadius - expectedLoad) <= 2f,
            $"load radius from camera h/fov/aspect ({_controller.CurrentLoadRadius:F1} vs {expectedLoad:F1})");
        Check(Mathf.Abs(_controller.CurrentUnloadRadius - _controller.CurrentLoadRadius * 1.6f) <= 1f,
            "unload radius = 1.6 × load radius");

        string hudText = _controller.Hud?.Text ?? "";
        Check(hudText.Contains("chunks=") && hudText.Contains("loadR=") && hudText.Contains("pins="),
            "HUD shows chunks/loadRadius/visible pins");

        // V7 zoom must recompute the streaming radius.
        float cameraHeight = _camera.CameraHeight;
        float radiusBeforeZoom = _controller.CurrentLoadRadius;
        _camera.SetV7FromHeight(cameraHeight + 500f);
        _controller.UpdateStreamingRadius(force: true);
        Check(_controller.CurrentLoadRadius > radiusBeforeZoom,
            $"V7 zoom out grows load radius ({radiusBeforeZoom:F0} → {_controller.CurrentLoadRadius:F0})");
        _camera.SetV7FromHeight(cameraHeight);
        _controller.UpdateStreamingRadius(force: true);

        // Far camera move: old chunks unload, new chunks load, no accumulation.
        Vector3 far = initialCamera;
        bool farFound = false;
        for (uint i = 0; i < document.OriginCount && i < 5000; i++) {
            if (!document.TryGetOriginCenter(i, out Vec3 coreCenter)) {
                continue;
            }

            Vector3 candidate = FsVec.ToGodot(coreCenter);
            if ((candidate - initialCamera).Length() < 2500f) {
                continue;
            }

            far = candidate;
            farFound = true;
            break;
        }

        Check(farFound, "found a far map position");
        if (farFound) {
            Check(await _controller.StreamToAsync(far, 120f), "far streaming settles");
            int farLoaded = _controller.LoadedChunkCount;
            GD.Print($"[map-editor] far move: chunks={farLoaded}/{total} pins={_controller.VisiblePinCount} " +
                     $"loadR={_controller.CurrentLoadRadius:F0} cam=({far.X:F0},{far.Z:F0})");
            Check(_controller.IsPositionLoaded(far), "new chunk at the far position is loaded");
            Check(!_controller.IsPositionLoaded(initialCamera), "old chunk (initial camera) unloaded");
            Check(farLoaded <= initialLoaded + 12,
                $"chunk count does not accumulate ({farLoaded} ≤ {initialLoaded}+12)");
            Check(_controller.VisiblePinCount > 0, "visible pins after moving");
            Check(_controller.VisiblePinCount < fullPins / 4, "pins stay filtered after moving");
        }

        // ---- mover whole-route (multi-chunk) behaviour ------------------------------------
        uint moverOrigin = uint.MaxValue;
        float moverSpan = 0f;
        Vector3 moverA = Vector3.Zero;
        Vector3 moverB = Vector3.Zero;
        bool haveMover = false;
        for (uint i = 0; i < document.OriginCount; i++) {
            if (document.GetOrigin(i) is not MbdFile.Mover mover || mover.nodeIndexs is not { Length: > 1 }) {
                continue;
            }

            Vector3 a = FsVec.ToGodot(document.GetNodePosition(mover.nodeIndexs[0]));
            Vector3 b = FsVec.ToGodot(document.GetNodePosition(mover.nodeIndexs[^1]));
            float span = a.DistanceTo(b);
            if (span < 1000f) {
                continue;
            }

            if (haveMover && i != 4700) {
                continue;
            }

            moverOrigin = i;
            moverSpan = span;
            moverA = a;
            moverB = b;
            haveMover = true;
            if (i == 4700) {
                break;
            }
        }

        Check(haveMover, "found a long-route mover (4700 when present)");
        if (haveMover) {
            GD.Print($"[map-editor] mover origin={moverOrigin} span={moverSpan:F0} m " +
                     $"A=({moverA.X:F0},{moverA.Z:F0}) B=({moverB.X:F0},{moverB.Z:F0})");

            Check(await _controller.StreamToAsync(moverA, 120f), "mover end A streaming settles");
            Check(_controller.IsPositionLoaded(moverA), "mover end A chunk loaded");
            int atA = _controller.CountSpawnedMoverInstances(moverOrigin);
            GD.Print($"[map-editor] mover@{moverA.X:F0}: instances={atA} totalMovers={_controller.SpawnedMoverInstanceTotal}");
            Check(atA == 1, $"mover spawned exactly once at end A ({atA})");

            Check(await _controller.StreamToAsync(moverB, 120f), "mover end B streaming settles");
            Check(_controller.IsPositionLoaded(moverB), "mover end B chunk loaded");
            Check(!_controller.IsPositionLoaded(moverA), "mover end A chunk unloaded");
            Check(_controller.CountSpawnedMoverInstances(moverOrigin) == 1,
                "mover still exactly 1 instance from the far-end host chunk");

            Vector3 routeCenter = (moverA + moverB) * 0.5f;
            Vector3 away = routeCenter + new Vector3(moverSpan * 1.5f + 6000f, 0f, moverSpan * 1.5f + 6000f);
            Check(await _controller.StreamToAsync(away, 120f), "far-from-route streaming settles");
            Check(!_controller.IsPositionLoaded(moverA) && !_controller.IsPositionLoaded(moverB),
                "both mover-end chunks unloaded far from the route");
            Check(_controller.CountSpawnedMoverInstances(moverOrigin) == 0,
                "mover freed only when no route chunk remains loaded");

            Check(await _controller.StreamToAsync(moverA, 120f), "return to mover end A streaming settles");
            Check(_controller.CountSpawnedMoverInstances(moverOrigin) == 1,
                "mover reappears exactly once at end A");
        }

        // E5 placeholder: selections that have no dedicated page (Model/Road/Prefab/Signs/BusStop/
        // City/Building/Mover/MissionModel all have one) reuse the same window frame with a placeholder.
        uint nonModelOrigin = uint.MaxValue;
        for (uint i = 0; i < document.OriginCount; i++) {
            if (document.GetOrigin(i) is { } candidate
                && candidate is not MbdFile.Model
                && candidate is not MbdFile.Road
                && candidate is not MbdFile.Prefab
                && candidate is not MbdFile.BusStop
                && candidate is not MbdFile.City
                && candidate is not MbdFile.Building
                && candidate is not MbdFile.Mover
                && candidate is not MbdFile.MissionModel) {
                nonModelOrigin = i;
                break;
            }
        }

        Check(nonModelOrigin != uint.MaxValue, "E5: found a non-Model origin for the placeholder");
        if (nonModelOrigin != uint.MaxValue) {
            Check(_controller.SelectOrigin(nonModelOrigin, out _), "E5: select non-Model origin");
            Check(_controller.OpenPropertyEditor(out string placeholderMessage),
                "E5: property window opens for a non-Model origin");
            GD.Print($"[map-editor] E5 placeholder: {placeholderMessage}");
            ModelPropertyEditor? propertyEditor = _controller.PropertyEditor;
            Check(propertyEditor is { IsOpen: true, IsModelOrigin: false },
                "E5: non-Model uses the placeholder schema");
            Check(propertyEditor?.Window?.Title == ModelPropertyEditor.PlaceholderTitle,
                $"E5: placeholder title ({propertyEditor?.Window?.Title})");
            Check(propertyEditor?.Window?.RowLabels.Contains("Properties") == true,
                "E5: placeholder row present");
            Check(propertyEditor?.Cancel() == true, "E5: placeholder window closes with Cancel");
        }

        // E5 patch: an origin outside the streamed range only edits the document (no node, no reload).
        int unloadChunksBefore = _controller.LoadedChunkCount;
        int unloadSpawnedBefore = _controller.SpawnedOriginNodeCount;
        uint unloadedOrigin = uint.MaxValue;
        ModelSnapshot unloadedSnapshot = default;
        for (uint i = 0; i < document.OriginCount && i < 6000; i++) {
            if (!document.TryReadModel(i, out ModelSnapshot candidateSnapshot)) {
                continue;
            }

            if (_controller.TryGetSpawnedOriginNodeInfo(i, out _, out _, out _)) {
                continue;
            }

            if (!document.TryGetOriginCenter(i, out Vec3 center)) {
                continue;
            }

            if (_controller.IsPositionLoaded(FsVec.ToGodot(center))) {
                continue;
            }

            unloadedOrigin = i;
            unloadedSnapshot = candidateSnapshot;
            break;
        }

        Check(unloadedOrigin != uint.MaxValue, "E5-patch: found a Model origin outside the streamed range");
        if (unloadedOrigin != uint.MaxValue) {
            byte newDepth = (byte)(unloadedSnapshot.Distance == 3 ? 0 : unloadedSnapshot.Distance + 1);
            var documentOnlyEdit = new ModelEdit {
                Position = unloadedSnapshot.Position,
                RotationDegrees = unloadedSnapshot.RotationDegrees,
                Scale = unloadedSnapshot.Scale,
                ModelNum = unloadedSnapshot.ModelNum,
                MatNum = unloadedSnapshot.MatNum,
                Distance = newDepth,
            };
            Check(_controller.ApplyModelProperties(unloadedOrigin, documentOnlyEdit, out string unloadedMessage),
                "E5-patch: apply to an unloaded origin succeeds");
            GD.Print($"[map-editor] E5-patch unloaded origin {unloadedOrigin}: {unloadedMessage}");
            Check(document.TryReadModel(unloadedOrigin, out ModelSnapshot unloadedAfter)
                  && unloadedAfter.Distance == newDepth,
                "E5-patch: unloaded origin document updated");
            Check(_controller.LoadedChunkCount == unloadChunksBefore
                  && _controller.SpawnedOriginNodeCount == unloadSpawnedBefore,
                "E5-patch: unloaded origin edit causes no reload and spawns no node");
            Check(!_controller.TryGetSpawnedOriginNodeInfo(unloadedOrigin, out _, out _, out _),
                "E5-patch: unloaded origin still has no Node3D mapping");
        }

        // E6: bus1 has real Road/Prefab/Sign origins (test-default only has one Model), so the
        // per-type property pages are exercised here while the bus1 document is still open.
        RunPropertyPageChecks(document);
    }

    /// <summary>E3/E4a phase B: switch to test-default and run the editor/edit/save assertions.</summary>
    async Task<bool> RunEditChecksAsync() {
        if (!_controller.OpenMap("test-default", out string openMessage)) {
            Check(false, $"open test-default ({openMessage})");
            return false;
        }

        Check(await _controller.WaitForMapReadyAsync(120f), "test-default map ready");

        IMapEditorDocument? document = _controller.Document;
        Check(document != null, "document opened");
        if (document == null) {
            return false;
        }

        string mapPath = _controller.CurrentMapPath;
        GD.Print($"[map-editor] map={mapPath} origins={document.OriginCount} nodes={document.NodeCount} " +
                 $"spawned={_controller.SpawnedOriginNodeCount}");

        // --- counts + 40 B tail -------------------------------------------------------------
        Check(document.OriginCount > 0, "origin count > 0");
        Check(document.NodeCount > 0, "node count > 0");
        Check(document.OriginCount == document.Map.originCount, "document origin count matches MbdFile");
        Check(document.NodeCount == document.Map.nodeCount, "document node count matches MbdFile");
        Check(document.Tail != null, "40 B editor tail present");
        Check(document.Map.HasEditorTail, "MbdFile.HasEditorTail");
        Check(document.Map.HasValidEditorTailMarker, "tail marker = 3d1t0rh34d3r");
        Check(_controller.SpawnedOriginNodeCount > 0, "at least one origin spawned as Node3D");

        Vec3 initialStart = document.Tail?.RunMapStart ?? Vec3.Zero;
        Vec3 initialCamera = document.Tail?.EditorCamera ?? Vec3.Zero;
        float initialV7 = document.Tail?.CameraParam ?? 0f;
        if (mapPath.EndsWith("/test-default.mbd", StringComparison.Ordinal)) {
            Check(Near(initialStart.x, 0f) && Near(initialStart.z, 0f), "test-default: tail start = (0,0,0)");
            Check(Near(initialCamera.y, 258.4f, 0.01f), "test-default: tail camera Y = 258.4");
            Check(Near(initialV7, 0.0496f, 1e-4f), "test-default: tail V7 = 0.0496");
        }

        // --- E4a: top-down camera -----------------------------------------------------------
        Check(_camera.IsTopDown, "camera starts top-down (forward ≈ -Y)");
        Check(Near(_camera.CameraHeight, MbdTailBlock.CameraHeightForParam(_camera.V7), 0.01f),
            "camera height = V7 × 10250 − 250");
        Check(Near(_camera.GlobalPosition.Y, _camera.CameraHeight, 0.01f),
            "camera Y follows the V7-derived height");

        Vector3 panBefore = _camera.GlobalPosition;
        float panV7 = _camera.V7;
        _camera.PanByPixels(new Vector2(140f, -80f));
        Check(!Near(_camera.GlobalPosition.X, panBefore.X) || !Near(_camera.GlobalPosition.Z, panBefore.Z),
            "RMB drag (PanByPixels) pans camera XZ");
        Check(Near(_camera.GlobalPosition.Y, panBefore.Y, 0.01f), "pan keeps the camera height");
        Check(Near(_camera.V7, panV7, 1e-6f), "pan keeps V7");
        _camera.PanByPixels(new Vector2(-140f, 80f)); // restore

        float zoomBefore = _camera.V7;
        _camera.AdjustV7(0.01f);
        Check(_camera.V7 > zoomBefore, "wheel/PgUp changes V7");
        Check(Near(MbdTailBlock.CameraHeightForParam(_camera.V7), _camera.GlobalPosition.Y, 0.05f),
            "|V7 × 10250 − 250 − camY| < 0.05 after zoom");
        _camera.SetV7(2f);
        Check(Near(_camera.V7, 1f), "V7 clamps to 1");
        _camera.SetV7(-1f);
        Check(Near(_camera.V7, 0f), "V7 clamps to 0");
        _camera.SetV7(zoomBefore);
        // RMB drag through the real input path (not just PanByPixels): press → motion → release.
        Vector3 cameraBeforeInputDrag = _camera.GlobalPosition;
        var rightPress = new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = true };
        _camera._UnhandledInput(rightPress);
        Check(_camera.IsPanning, "RMB press starts the pan gesture");
        Vector3 dragBefore = _camera.GlobalPosition;
        var dragMotion = new InputEventMouseMotion { Relative = new Vector2(90f, -45f) };
        _camera._UnhandledInput(dragMotion);
        Check(!Near(_camera.GlobalPosition.X, dragBefore.X) || !Near(_camera.GlobalPosition.Z, dragBefore.Z),
            "RMB drag input event pans camera XZ");
        var rightRelease = new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = false };
        _camera._UnhandledInput(rightRelease);
        Check(!_camera.IsPanning, "RMB release ends the pan gesture");
        // Restore the view: headless viewports can be tiny (64 px), so this drag can be far in world units.
        _camera.SetTopDownXz(cameraBeforeInputDrag);

        // Wheel + PgUp through the input path both resize V7 (camera height).
        float wheelV7 = _camera.V7;
        _camera._UnhandledInput(new InputEventMouseButton {
            ButtonIndex = MouseButton.WheelUp, Pressed = true,
        });
        Check(_camera.V7 < wheelV7, "wheel-up input event zooms in (V7 down)");
        float pageV7 = _camera.V7;
        _camera._UnhandledInput(new InputEventKey { Keycode = Key.Pageup, Pressed = true });
        Check(_camera.V7 > pageV7, "PageUp input event raises V7");
        _camera.SetV7(zoomBefore);

        // --- E4a: coloured node pins -------------------------------------------------------
        EditorPins? pins = _controller.Pins;
        Check(pins != null, "pin layer exists");
        if (pins != null) {
            Check(pins.PinCount(EditorPinCategory.Origin) >= 1, "≥1 red origin pin");
            Check(pins.PinCount(EditorPinCategory.Node) >= 1, "≥1 green node pin");
            Check(pins.TotalPinCount >= 2, "pin total ≥ 2");
            Check(pins.LastBuildMilliseconds >= 0, "pin build timing recorded");
            Check(pins.Pins.Any(p => p.Category == EditorPinCategory.Origin && p.OriginIndex == 0),
                "origin 0 has an origin pin");
            Check(EditorPins.TextureNameFor(EditorPinCategory.Origin) == EditorPins.NodeOriginTexture,
                "origin pins use ico_node_in (red)");
            Check(EditorPins.TextureNameFor(EditorPinCategory.Node) == EditorPins.NodeTexture,
                "node pins use ico_node_all (green)");
            Check(EditorPins.TextureNameFor(EditorPinCategory.Sign) == EditorPins.SignTexture,
                "sign pins use ico_node_sign");
            Check(EditorPins.TextureNameFor(EditorPinCategory.CutPlane) == EditorPins.CutPlaneTexture,
                "cut-plane pins use ico_node_cut");
            Check(EditorPins.TextureNameFor(EditorPinCategory.BusStop) == EditorPins.BusStopTexture,
                "bus-stop pins use ico_node_start");
            Check(pins.Pins.All(p => pins.LoadedTextureNames.Contains(p.TextureStem)),
                $"every pin uses a loaded official DDS icon ({string.Join(",", pins.LoadedTextureNames)})");
            Check(pins.LoadedTextureNames.Contains(EditorPins.NodeOriginTexture)
                  && pins.LoadedTextureNames.Contains(EditorPins.SelectionTexture),
                "ico_node_in + ico_node_sel loaded from base");
            Check(GamePaths.Vfs.Exists("/material/editor/ico_node_all.mat")
                  && GamePaths.Vfs.Exists("/material/editor/ico_node_cut.mat")
                  && GamePaths.Vfs.Exists("/material/editor/ico_node_sign.mat")
                  && GamePaths.Vfs.Exists("/material/editor/ico_node_start.mat"),
                "official ico_node_* assets present in VFS");
            Check(pins.MissingTextures.Count == 0,
                $"no missing pin textures ({string.Join(",", pins.MissingTextures)})");
            Check(Mathf.Abs(EditorPins.PinPixelSize - 12f) < 0.001f, "pin size constant = 12 px");

            EditorPin origin0Pin = pins.Pins.First(p =>
                p.Category == EditorPinCategory.Origin && p.OriginIndex == 0);
            Check(origin0Pin.TextureStem == EditorPins.NodeOriginTexture,
                $"origin 0 pin texture = ico_node_in ({origin0Pin.TextureStem})");
            EditorPin node0Pin = pins.Pins.First(p =>
                p.Category == EditorPinCategory.Node && p.NodeIndex == 0);
            bool nodeFlagIsOrigin = (document.Map.nodes[0].flag & 1u) != 0u;
            string expectedNodeTexture = nodeFlagIsOrigin
                ? EditorPins.NodeOriginTexture
                : EditorPins.NodeTexture;
            Check(node0Pin.TextureStem == expectedNodeTexture,
                $"node 0 texture follows flag bit0 ({document.Map.nodes[0].flag:x} → {node0Pin.TextureStem})");

            _controller.RebuildPins();
            float viewportHeight = _camera.GetViewport().GetVisibleRect().Size.Y;
            float expectedWorldSize = EditorPins.PinPixelSize
                                      * 2f * Mathf.Max(_camera.CameraHeight, 1f)
                                      * Mathf.Tan(Mathf.DegToRad(_camera.Fov) * 0.5f) / viewportHeight;
            Check(Mathf.Abs(pins.PinWorldSize - expectedWorldSize) <= expectedWorldSize * 0.01f,
                $"pin world size keeps 12 px ({pins.PinWorldSize:F3} m vs {expectedWorldSize:F3} m)");

            EditorPin originPin = pins.Pins.First(p => p.Category == EditorPinCategory.Origin && p.OriginIndex == 0);
            Check(_controller.TryGetOriginCenter(0, out Vector3 pinCenter), "origin 0 centre for pin click");
            _camera.SetTopDownXz(new Vector3(pinCenter.X, 0f, pinCenter.Z));
            _camera.SetV7FromHeight(160f);
            Vector2 pinScreen = _camera.UnprojectPosition(originPin.Position);
            bool pinClicked = _controller.TrySelectPinScreen(pinScreen, out string pinMessage);
            GD.Print($"[map-editor] pin click: {pinMessage}");
            Check(pinClicked, "screen click selects a pin");
            Check(_controller.SelectedPin is { Category: EditorPinCategory.Origin }, "selected pin is an origin pin");
            Check(_controller.SelectedOrigin == 0, "pin click selects origin 0");
            Check(pins.HasSelection, "pin layer highlights the selection");
            Check(pins.SelectionTextureName == "ico_node_sel", "selection uses ico_node_sel");
            Check(pins.LoadedTextureNames.Contains("ico_node_sel"), "ico_node_sel icon loaded");
        }

        // --- E4a: bottom HUD ---------------------------------------------------------------
        EditorHud? bottomHud = _controller.BottomHud;
        Check(bottomHud != null, "bottom HUD exists");
        if (bottomHud != null) {
            Check(bottomHud.HasControls, "bottom HUD has all controls");
            Check(bottomHud.ButtonCount == 9, "bottom HUD has 9 buttons");
            foreach (string label in new[] {
                         "New Map", "Load Map", "Save Map", "Set Defaults", "Build Map", "Run Map",
                         "Quit", "Help", "Settings" }) {
                Check(bottomHud.ButtonLabels.Contains(label), $"HUD button '{label}'");
            }

            Check(bottomHud.CoordinateText.StartsWith("[", StringComparison.Ordinal)
                  && bottomHud.CoordinateText.EndsWith("]", StringComparison.Ordinal),
                $"HUD coordinate shows [ x , z ] ({bottomHud.CoordinateText})");
            Check(bottomHud.GridText.EndsWith("cm", StringComparison.Ordinal),
                $"HUD grid value in cm ({bottomHud.GridText})");
            Check(bottomHud.ItemTypeText.Length > 0, $"HUD current item type ({bottomHud.ItemTypeText})");
            Check(bottomHud.EditModeText.Length > 0, $"HUD current edit mode ({bottomHud.EditModeText})");
            bool helpShown = bottomHud.ToggleHelp();
            Check(helpShown, "Help opens the help placeholder");
            Check(bottomHud.HelpVisible, "help placeholder visible");
            Check(!bottomHud.ToggleHelp(), "Help toggles the help placeholder off");
            Check(bottomHud.PressButton("Set Defaults"), "Set Defaults button is wired");
            Check(bottomHud.PressButton("Save Map"), "Save Map button is wired");
            // Distance culling: a tiny filter radius must drop pins (the selected pin is forced kept),
            // then restoring the radius brings the full set back.
            if (pins != null) {
                int fullPinCount = pins.TotalPinCount;
                _controller.PinRadiusOverride = 1f;
                _controller.RebuildPins();
                Check(pins.TotalPinCount < fullPinCount,
                    $"pin radius culling (1 m → {pins.TotalPinCount}/{fullPinCount})");
                _controller.PinRadiusOverride = null;
                _controller.RebuildPins();
                Check(pins.TotalPinCount == fullPinCount, "pin rebuild restores the full set");
            }

            Check(File.Exists(MapFileWriter.UserMapPath(_controller.CurrentMapName)),
                "Save Map button wrote the user map file");
            Check(bottomHud.StatusText.Contains("saved", StringComparison.OrdinalIgnoreCase),
                $"HUD status shows the save result ({bottomHud.StatusText})");
        }

        // --- pick the Model -----------------------------------------------------------------
        Check(document.OriginCount >= 1, "pick target origin exists");
        Check(_controller.TryGetOriginCenter(0, out Vector3 center), "origin 0 has a world center");
        _camera.SetTopDownXz(new Vector3(center.X, 0f, center.Z));
        _camera.SetV7FromHeight(160f);
        Vector3 from = _camera.GlobalPosition;
        Vector3 direction = Vector3.Down;
        bool rayPicked = _controller.TrySelectRay(from, direction, out string pickMessage);
        GD.Print($"[map-editor] ray pick: {pickMessage}");
        Check(rayPicked, "ray pick selects an origin");
        Check(_controller.SelectedOrigin == 0, "ray pick selects origin 0");
        Check(document.GetOrigin(0) is MbdFile.Model, "origin 0 is a Model");
        bool projectionPicked = _controller.TrySelectOriginByProjection(0, out string projectionMessage);
        GD.Print($"[map-editor] projection pick: {projectionMessage}");
        Check(projectionPicked, "projection pick selects origin 0");

        // --- move the node (grid snapped) ---------------------------------------------------
        Check(document.TryGetOriginAnchorNode(0, out uint anchorNode), "origin 0 anchor node");
        Vec3 before = document.GetNodePosition(anchorNode);
        float expectedX = MathF.Round((before.x + 1f) / 1f) * 1f;
        bool moved = _controller.NudgeSelected(Vector3.Right, fine: false, out string moveMessage);
        Check(moved, "nudge moves the selected node");
        Vec3 after = document.GetNodePosition(anchorNode);
        Check(!Near(after.x, before.x), "node X changed");
        Check(Near(after.x, expectedX), $"node X snapped to grid ({before.x:F3} → {after.x:F3}, expected {expectedX:F3})");
        Check(Near(after.z, before.z), "node Z unchanged by X nudge");
        Check(document.IsDirty, "document dirty after edit");
        Check(_controller.TryGetSpawnedOriginPosition(0, out Vector3 spawnedPosition)
              && spawnedPosition.IsEqualApprox(FsVec.ToGodot(after)),
            "spawned Node3D follows the moved node");

        // --- tail start from selection ------------------------------------------------------
        Check(_controller.SetStartPositionFromSelection(out string startMessage), "S writes tail start");
        Check(document.Tail != null && Near(document.Tail.RunMapStart.y, after.y, 1e-4f),
            "tail start Y = selection");

        // --- tail camera from viewport ------------------------------------------------------
        _camera.SetTopDownXz(new Vector3(center.X - 9f, 0f, center.Z + 17f));
        _camera.SetV7FromHeight(95f);
        Vector3 cameraPosition = _camera.GlobalPosition;
        Check(_controller.SetEditorCameraFromViewport(out string cameraMessage), "C writes tail camera");
        Check(document.Tail != null && Near(document.Tail.EditorCamera.x, cameraPosition.X, 1e-4f)
              && Near(document.Tail.EditorCamera.z, cameraPosition.Z, 1e-4f),
            "tail camera XZ = viewport camera XZ");
        Check(document.Tail != null && Near(document.Tail.EditorCamera.y, cameraPosition.Y, 1e-4f),
            "tail camera Y = derived camera height");
        float expectedV7 = Mathf.Clamp((cameraPosition.Y + 250f) / 10250f, 0f, 1f);
        Check(document.Tail != null && Near(document.Tail.CameraParam, expectedV7, 1e-5f),
            $"V7 derived from camera Y ({cameraPosition.Y:F2} → {expectedV7:F6})");
        Check(document.Tail != null
              && Near(MbdTailBlock.CameraHeightForParam(document.Tail.CameraParam), cameraPosition.Y, 0.05f),
            "V7 × 10250 − 250 = camera Y (±0.05 m)");

        // --- save to the temp user directory + reload --------------------------------------
        Check(_controller.SaveMap(out string saveMessage), "save map atomically");
        string savedPath = MapFileWriter.UserMapPath(_controller.CurrentMapName);
        Check(File.Exists(savedPath), $"saved file exists ({savedPath})");
        byte[] savedBytes = ReadAllBytesSafe(savedPath);
        byte[] serialized = document.Serialize();
        Check(savedBytes.Length == serialized.Length, "saved length = serialized length");
        Check(savedBytes.AsSpan().SequenceEqual(serialized), "saved bytes = serialized bytes");

        var reloaded = MbdFile.FromBytes(savedBytes);
        Check(reloaded.HasEditorTail, "reloaded map keeps the 40 B tail");
        Check(reloaded.HasValidEditorTailMarker, "reloaded map keeps the tail marker");
        Vec3 reloadedAnchor = reloaded.nodes[anchorNode].position;
        Check(Near(reloadedAnchor.x, after.x) && Near(reloadedAnchor.z, after.z),
            "reloaded node position matches the edit");
        Vec3 writtenStart = document.Tail?.RunMapStart ?? Vec3.Zero;
        Vec3 writtenCamera = document.Tail?.EditorCamera ?? Vec3.Zero;
        float writtenV7 = document.Tail?.CameraParam ?? 0f;
        var reloadedTail = MbdTailBlock.FromMbd(reloaded);
        Check(reloadedTail != null
              && Near(reloadedTail.RunMapStart.x, writtenStart.x)
              && Near(reloadedTail.RunMapStart.y, writtenStart.y)
              && Near(reloadedTail.RunMapStart.z, writtenStart.z),
            "reloaded tail start matches the written document");
        Check(reloadedTail != null
              && Near(reloadedTail.EditorCamera.x, writtenCamera.x)
              && Near(reloadedTail.EditorCamera.y, writtenCamera.y),
            "reloaded tail camera matches the written document");
        Check(reloadedTail != null && Near(reloadedTail.CameraParam, writtenV7, 1e-7f),
            "reloaded V7 matches the written document");
        Check(reloaded.ToBytes().AsSpan().SequenceEqual(savedBytes), "reloaded map re-serializes byte-identically");
        Check(!document.IsDirty, "document clean after save");

        // --- undo/redo ----------------------------------------------------------------------
        Check(_controller.Undo(out string undoCamera), "undo tail-camera edit");
        Check(_controller.Undo(out string undoStart), "undo tail-start edit");
        Check(_controller.Undo(out string undoMove), "undo node move");
        GD.Print($"[map-editor] undo: {undoCamera} / {undoStart} / {undoMove}");
        Vec3 rolledBack = document.GetNodePosition(anchorNode);
        Check(Near(rolledBack.x, before.x) && Near(rolledBack.z, before.z), "undo restores the node position");
        Check(document.Tail != null
              && Near(document.Tail.RunMapStart.x, initialStart.x, 1e-5f)
              && Near(document.Tail.RunMapStart.z, initialStart.z, 1e-5f),
            "undo restores the tail start");
        Check(document.Tail != null
              && Near(document.Tail.EditorCamera.x, initialCamera.x, 1e-5f)
              && Near(document.Tail.EditorCamera.y, initialCamera.y, 1e-5f),
            "undo restores the tail camera");
        Check(document.IsDirty, "document dirty after undo");
        Check(_controller.Redo(out string redoMessage), "redo node move");
        Check(Near(document.GetNodePosition(anchorNode).x, after.x), "redo re-applies the move");

        // --- console: editor command + edit fallback/reload ---------------------------------
        Check(DebugConsole.Instance != null, "DebugConsole autoload present");
        if (DebugConsole.Instance != null) {
            string? beforeLog = DebugConsole.Instance.Session.Log.Newest?.Text;
            int infoCode = DebugConsole.Instance.Execute("editor info");
            string? infoLine = DebugConsole.Instance.Session.Log.Newest?.Text;
            GD.Print($"[map-editor] `editor info` → {infoCode}: {infoLine}");
            Check(infoCode == -2, "`editor info` returns -2");
            Check(infoLine != null && infoLine.StartsWith("editor: map=", StringComparison.Ordinal),
                "`editor info` reports the open map");

            int selectCode = DebugConsole.Instance.Execute("editor select 0");
            Check(selectCode == -2, "`editor select 0` returns -2");

            DebugConsole.Instance.UnregisterMapEditorHost(_consoleHost);
            int fallbackCode = DebugConsole.Instance.Execute("edit");
            string? fallbackLine = DebugConsole.Instance.Session.Log.Newest?.Text;
            GD.Print($"[map-editor] `edit` without host → {fallbackCode}: {fallbackLine}");
            Check(fallbackCode == -2, "`edit` without host returns -2");
            Check(fallbackLine == "edit: not implemented in this port",
                "`edit` without host keeps the original not-implemented text");

            DebugConsole.Instance.RegisterMapEditorHost(_consoleHost);
            int editCode = DebugConsole.Instance.Execute("edit test-default");
            string? editLine = DebugConsole.Instance.Session.Log.Newest?.Text;
            GD.Print($"[map-editor] `edit test-default` → {editCode}: {editLine}");
            Check(editCode == -2, "`edit test-default` with host returns -2");
            Check(editLine != null && editLine.StartsWith("edit: opened /map/test-default.mbd", StringComparison.Ordinal),
                "`edit test-default` reloads the map through the host");
            bool reloadReady = await _controller.WaitForMapReadyAsync(120f);
            Check(reloadReady, "console-driven reload becomes ready");
            Check(_controller.Document?.OriginCount == document.OriginCount, "reloaded document keeps the origin count");

            int bareEditCode = DebugConsole.Instance.Execute("edit");
            string? bareEditLine = DebugConsole.Instance.Session.Log.Newest?.Text;
            GD.Print($"[map-editor] bare `edit` → {bareEditCode}: {bareEditLine}");
            Check(bareEditCode == -2, "bare `edit` with host reloads the current map");
            Check(await _controller.WaitForMapReadyAsync(120f), "bare-`edit` reload becomes ready");
            _ = beforeLog;
        }

        RunPropertyWindowChecks();
        return _failures == 0;
    }

    /// <summary>
    /// E5: Model property window — schema rows, apply/undo, Cancel, Use as Default, P/Esc and
    /// double-click pin opening, plus Node3D view synchronisation.
    /// </summary>
    void RunPropertyWindowChecks() {
        GD.Print("=== E5: Model property window ===");

        IMapEditorDocument? document = _controller.Document;
        Check(document != null, "E5: document open");
        if (document == null) {
            return;
        }

        Check(document.OriginCount > 0 && document.GetOrigin(0) is MbdFile.Model, "E5: origin 0 is a Model");
        Check(document.TryReadModel(0, out ModelSnapshot original), "E5: TryReadModel origin 0");
        Check(_controller.SelectOrigin(0, out _), "E5: select Model origin 0");

        SelectionOverlay? overlay = _controller.Overlay;
        Check(overlay != null, "E5: selection overlay exists");
        Check(overlay?.GetNodeOrNull("selection_marker") == null,
            "E5: selection no longer adds a sphere marker");
        Check(overlay?.Visible == true, "E5: wireframe still highlights the selection");
        Check(overlay?.GetChildCount() == 1, $"E5: overlay only has the wireframe ({overlay?.GetChildCount()} child)");

        ModelPropertyEditor? editor = _controller.PropertyEditor;
        Check(editor != null, "E5: property editor exists");
        if (editor == null) {
            return;
        }

        Check(!editor.IsOpen, "E5: window closed initially");
        Check(_controller.OpenPropertyEditor(out string openMessage), "E5: open property window");
        GD.Print($"[map-editor] E5 open: {openMessage}");
        Check(editor.IsOpen && editor.Window?.IsOpen == true, "E5: window visible");

        PropertyWindow? window = editor.Window;
        Check(window != null, "E5: PropertyWindow node exists");
        if (window == null) {
            return;
        }

        Check(window.Title == ModelPropertyEditor.ModelTitle, $"E5: window title ({window.Title})");
        foreach (string label in new[] {
                     PropertyWindow.OkLabel, PropertyWindow.UseAsDefaultLabel, PropertyWindow.CancelLabel }) {
            Check(window.ButtonLabels.Contains(label), $"E5: button '{label}'");
        }

        Check(window.RowCount >= 6, $"E5: schema rows built ({window.RowCount})");
        foreach (string label in new[] { "Position", "Rotation", "Scale", "Model", "Type", "Depth" }) {
            Check(window.RowLabels.Contains(label), $"E5: row '{label}'");
        }

        // OK is the primary action: filled accent background + white/larger label; the other two stay flat.
        Button? okButton = window.GetButton(PropertyWindow.OkLabel);
        Button? cancelButton = window.GetButton(PropertyWindow.CancelLabel);
        Check(okButton != null && cancelButton != null, "E5: OK/Cancel button nodes exist");
        Check(window.IsPrimaryButton(PropertyWindow.OkLabel)
              && !window.IsPrimaryButton(PropertyWindow.CancelLabel)
              && !window.IsPrimaryButton(PropertyWindow.UseAsDefaultLabel),
            "E5: only OK is the primary button");
        Check(okButton?.GetThemeStylebox("normal") is StyleBoxFlat okStyle
              && okStyle.BgColor == PropertyWindow.PrimaryAccentColor,
            "E5: OK button uses the accent background");
        Check(cancelButton?.HasThemeStyleboxOverride("normal") == false,
            "E5: Cancel keeps the default flat style");
        Check(okButton?.GetThemeColor("font_color") == Colors.White,
            "E5: OK button label is white");

        Check(editor.Snapshot is ModelSnapshot windowSnapshot && SnapshotsEqual(windowSnapshot, original),
            "E5: window fields equal TryReadModel");
        Check(editor.PositionTexts.Count == 3
              && editor.PositionTexts[0] == original.Position.x.ToString("F5", System.Globalization.CultureInfo.InvariantCulture),
            $"E5: Position field decimals ({string.Join(",", editor.PositionTexts)})");

        // Pick another real model.def entry (if available) so the Model/Type dropdowns are exercised.
        ModelDefLoader.EnsureLoaded();
        uint newModelNum = original.ModelNum;
        for (int i = 0; i < ModelDefLoader.Count; i++) {
            ModelDefEntry? entry = ModelDefLoader.GetEntry(i);
            if (entry == null || string.IsNullOrEmpty(entry.PmdPath) || entry.ModelNum == original.ModelNum) {
                continue;
            }

            newModelNum = entry.ModelNum;
            break;
        }

        var newPosition = new Vec3(original.Position.x + 11.25f, original.Position.y + 2.5f,
            original.Position.z - 3.75f);
        var newRotation = new Vec3(original.RotationDegrees.x + 15f, -423f, original.RotationDegrees.z + 7.5f);
        var newScale = new Vec3(1.25f, 0.75f, 2.5f);

        Check(editor.SetFieldsForTest(newPosition, newRotation, newScale, newModelNum, 0, 2),
            "E5: edit fields through the schema widgets");
        Check(editor.TypeLookNames.Count >= 1, $"E5: Type list loaded ({string.Join("/", editor.TypeLookNames)})");
        Check(editor.Apply(out string applyMessage), "E5: OK applies the edit");
        GD.Print($"[map-editor] E5 apply: {applyMessage}");
        Check(!editor.IsOpen, "E5: window closes on OK");

        Check(document.TryReadModel(0, out ModelSnapshot edited), "E5: read applied Model");
        Check(Vec3Near(edited.Position, newPosition, 1e-4f), "E5: document Position applied");
        Check(Vec3Near(edited.RotationDegrees, newRotation, 1e-4f), "E5: document Rotation applied (degrees, unnormalised)");
        Check(Vec3Near(edited.Scale, newScale, 1e-4f), "E5: document Scale applied");
        Check(edited.ModelNum == newModelNum, $"E5: document ModelNum applied ({edited.ModelNum})");
        Check(edited.MatNum == 0, "E5: document MatNum applied (default look)");
        Check(edited.Distance == 2, $"E5: document depth applied ({edited.Distance})");
        Check(document.IsDirty, "E5: document dirty after apply");

        Check(_controller.TryGetSpawnedModelTransform(0, out Vector3 nodePosition, out Vector3 nodeRotation,
                  out Vector3 nodeScale), "E5: spawned Model Node3D exists");
        Check(Vec3Near(FsVec.ToGodot(edited.Position), nodePosition, 1e-3f), "E5: spawned Node3D position synced");
        Check(Vec3Near(FsVec.ToGodot(edited.RotationDegrees), nodeRotation, 1e-3f), "E5: spawned Node3D rotation synced");
        Check(Vec3Near(FsVec.ToGodot(edited.Scale), nodeScale, 1e-3f), "E5: spawned Node3D scale synced");

        Check(_controller.Undo(out _), "E5: undo the property edit");
        Check(document.TryReadModel(0, out ModelSnapshot undone) && SnapshotsEqual(undone, original),
            "E5: undo restores the document fields");
        Check(_controller.TryGetSpawnedModelTransform(0, out Vector3 restoredPosition, out Vector3 restoredRotation,
                  out Vector3 restoredScale)
              && Vec3Near(restoredPosition, FsVec.ToGodot(original.Position), 1e-3f)
              && Vec3Near(restoredRotation, FsVec.ToGodot(original.RotationDegrees), 1e-3f)
              && Vec3Near(restoredScale, FsVec.ToGodot(original.Scale), 1e-3f),
            "E5: undo restores the spawned Node3D transform");

        // Re-open, modify, Cancel: the document must stay untouched.
        Check(_controller.OpenPropertyEditor(out _) && editor.IsOpen, "E5: reopen after undo");
        Check(editor.SetFieldsForTest(newPosition, newRotation, newScale, newModelNum, 0, 3), "E5: modify before Cancel");
        Check(editor.Cancel(), "E5: Cancel closes the window");
        Check(document.TryReadModel(0, out ModelSnapshot afterCancel) && SnapshotsEqual(afterCancel, original),
            "E5: Cancel does not modify the document");

        // Use as Default stores the session default (no document change).
        Check(_controller.OpenPropertyEditor(out _) && editor.IsOpen, "E5: reopen for Use as Default");
        Check(editor.SetFieldsForTest(newPosition, newRotation, newScale, newModelNum, 0, 1),
            "E5: set default fields");
        Check(editor.UseAsDefault(out string defaultMessage), "E5: Use as Default succeeds");
        GD.Print($"[map-editor] E5 default: {defaultMessage}");
        Check(EditorPropertyDefaults.Model is ModelSnapshot stored
              && Vec3Near(stored.Position, newPosition, 1e-4f)
              && stored.ModelNum == newModelNum
              && stored.Distance == 1,
            "E5: session Model defaults stored");
        Check(document.TryReadModel(0, out ModelSnapshot afterDefault) && SnapshotsEqual(afterDefault, original),
            "E5: Use as Default does not modify the document");
        Check(editor.Cancel(), "E5: close after Use as Default");

        // P toggles detail mode (it no longer opens the window directly); Esc leaves the mode.
        Check(!_controller.DetailMode, "E5: detail mode off initially");
        _controller._UnhandledInput(new InputEventKey { Keycode = Key.P, Pressed = true });
        Check(_controller.DetailMode, "E5: P enters detail mode");
        Check(_controller.EditMode == "Detail", $"E5: HUD edit mode shows Detail ({_controller.EditMode})");
        Check(!editor.IsOpen, "E5: P alone does not open the detail page");
        _controller._UnhandledInput(new InputEventKey { Keycode = Key.Escape, Pressed = true });
        Check(!_controller.DetailMode && !editor.IsOpen, "E5: Esc exits detail mode");
        _controller._UnhandledInput(new InputEventKey { Keycode = Key.P, Pressed = true });
        _controller._UnhandledInput(new InputEventKey { Keycode = Key.P, Pressed = true });
        Check(!_controller.DetailMode, "E5: P toggles detail mode off again");
        Check(document.TryReadModel(0, out ModelSnapshot afterEsc) && SnapshotsEqual(afterEsc, original),
            "E5: Esc/detail mode does not modify the document");

        // Double-click a Model pin opens the dialog.
        Check(_controller.TryGetOriginCenter(0, out Vector3 originCenter), "E5: origin 0 centre available");
        _camera.SetTopDownXz(new Vector3(originCenter.X, 0f, originCenter.Z));
        _camera.SetV7FromHeight(160f);
        _controller.RebuildPins();
        EditorPins? pins = _controller.Pins;
        bool pinFound = false;
        EditorPin originPin = default;
        if (pins != null) {
            foreach (EditorPin candidate in pins.Pins) {
                if (candidate.Category == EditorPinCategory.Origin && candidate.OriginIndex == 0) {
                    originPin = candidate;
                    pinFound = true;
                    break;
                }
            }
        }

        Check(pinFound, "E5: origin 0 pin available for double-click");
        if (pinFound) {
            Vector2 pinScreen = _camera.UnprojectPosition(originPin.Position);

            // Detail mode: a plain single click on the pin selects it and opens the detail page.
            _controller._UnhandledInput(new InputEventKey { Keycode = Key.P, Pressed = true });
            Check(_controller.DetailMode, "E5: detail mode armed before clicking the pin");
            _controller._UnhandledInput(new InputEventMouseButton {
                ButtonIndex = MouseButton.Left,
                Pressed = true,
                Position = pinScreen,
            });
            Check(editor.IsOpen, "E5: detail click opens the detail page");
            Check(_controller.SelectedOrigin == 0, "E5: detail click selects origin 0");
            Check(!_controller.DetailMode, "E5: opening the detail page disarms detail mode");
            _controller._UnhandledInput(new InputEventKey { Keycode = Key.Escape, Pressed = true });
            Check(!editor.IsOpen, "E5: Esc closes the detail page");

            _controller._UnhandledInput(new InputEventMouseButton {
                ButtonIndex = MouseButton.Left,
                Pressed = true,
                DoubleClick = true,
                Position = pinScreen,
            });
            Check(editor.IsOpen, "E5: double-clicking the Model pin opens the window");
            _controller._UnhandledInput(new InputEventKey { Keycode = Key.Escape, Pressed = true });
            Check(!editor.IsOpen, "E5: Esc closes after double-click");
        }

        RunLiveModelRebuildChecks(document);
    }

    /// <summary>
    /// E6: the per-type property pages (Road Edge Properties / Prefab Edge / Signs) driven through the
    /// same controller dispatch as the UI. Each helper owns its assertions and reports via <see cref="Check"/>.
    /// </summary>
    void RunPropertyPageChecks(IMapEditorDocument document) {
        GD.Print("=== E6: Road/Prefab/Signs property pages ===");
        RoadPropertyEditorChecks.Run(_controller, Check);
        PrefabPropertyEditorChecks.Run(_controller, Check);
        SignPropertyEditorChecks.Run(_controller, Check);
        BusStopPropertyEditorChecks.Run(_controller, Check);
        CityPropertyEditorChecks.Run(_controller, Check);
        BuildingPropertyEditorChecks.Run(_controller, Check);
        MoverPropertyEditorChecks.Run(_controller, Check);
        MissionModelPropertyEditorChecks.Run(_controller, Check);
    }

    /// <summary>
    /// E5 patch (task-13): changing Model (modelNum) or Type (matNum) must rebuild the spawned Node3D
    /// in place — immediately, without any chunk/map reload — and Undo/Redo must do the same.
    /// </summary>
    void RunLiveModelRebuildChecks(IMapEditorDocument document) {
        GD.Print("=== E5 patch: live Model rebuild ===");
        ModelPropertyEditor? propertyEditor = _controller.PropertyEditor;
        Check(document.TryReadModel(0, out ModelSnapshot baseline), "live: baseline snapshot");
        Check(_controller.TryGetSpawnedOriginNodeInfo(0, out ulong oldInstanceId, out string oldName,
                  out string oldMesh), "live: baseline spawned node info");
        Check(_controller.TryGetSpawnedModelTransform(0, out Vector3 baselinePosition, out Vector3 baselineRotation,
                  out Vector3 baselineScale), "live: baseline transform");
        int chunksBefore = _controller.LoadedChunkCount;
        int totalBefore = _controller.TotalChunkCount;
        int spawnedBefore = _controller.SpawnedOriginNodeCount;
        GD.Print($"[map-editor] live baseline: node='{oldName}' chunks={chunksBefore}/{totalBefore} " +
                 $"spawned={spawnedBefore} model={baseline.ModelNum} type={baseline.MatNum}");

        // Failure path: a modelNum that model.def cannot resolve must keep the old node and leave the
        // document untouched (no empty node, no stale _spawnedNodes mapping).
        var invalidEdit = new ModelEdit {
            Position = baseline.Position,
            RotationDegrees = baseline.RotationDegrees,
            Scale = baseline.Scale,
            ModelNum = 999999,
            MatNum = 0,
            Distance = baseline.Distance,
        };
        Check(!_controller.ApplyModelProperties(0, invalidEdit, out string invalidMessage),
            "live: invalid modelNum is rejected");
        GD.Print($"[map-editor] live invalid model: {invalidMessage}");
        Check(document.TryReadModel(0, out ModelSnapshot afterInvalid)
              && afterInvalid.ModelNum == baseline.ModelNum,
            "live: failed rebuild leaves the document unchanged");
        Check(_controller.TryGetSpawnedOriginNodeInfo(0, out ulong invalidInstanceId, out _, out string invalidMesh)
              && invalidInstanceId == oldInstanceId
              && invalidMesh == oldMesh,
            "live: failed rebuild keeps the old node instance/mesh");
        Check(_controller.LoadedChunkCount == chunksBefore
              && _controller.SpawnedOriginNodeCount == spawnedBefore,
            "live: failed rebuild does not reload or disturb the scene");

        // ---- ModelNum change → in-place rebuild ---------------------------------------------
        ModelDefLoader.EnsureLoaded();
        uint newModelNum = baseline.ModelNum;
        bool targetFound = false;
        int attempts = 0;
        for (int i = 0; i < ModelDefLoader.Count && attempts < 16; i++) {
            ModelDefEntry? entry = ModelDefLoader.GetEntry(i);
            if (entry == null || string.IsNullOrEmpty(entry.PmdPath) || entry.ModelNum == baseline.ModelNum) {
                continue;
            }

            attempts++;
            var edit = new ModelEdit {
                Position = baseline.Position,
                RotationDegrees = baseline.RotationDegrees,
                Scale = baseline.Scale,
                ModelNum = entry.ModelNum,
                MatNum = 0,
                Distance = baseline.Distance,
            };
            if (_controller.ApplyModelProperties(0, edit, out string attemptMessage)) {
                newModelNum = entry.ModelNum;
                targetFound = true;
                GD.Print($"[map-editor] live model change: {attemptMessage}");
                break;
            }

            GD.Print($"[map-editor] live model candidate {entry.ModelNum} not buildable: {attemptMessage}");
        }

        Check(targetFound, "live: found a rebuildable alternative model.def entry");
        if (targetFound) {
            Check(document.TryReadModel(0, out ModelSnapshot afterModel) && afterModel.ModelNum == newModelNum,
                $"live: document modelNum updated ({newModelNum})");
            bool hasInfo = _controller.TryGetSpawnedOriginNodeInfo(0, out ulong newInstanceId, out string newName,
                out string newMesh);
            Check(hasInfo, "live: rebuilt node info");
            Check(newInstanceId != oldInstanceId, "live: Node3D instance replaced");
            Check(newName.Contains(newModelNum.ToString(), StringComparison.Ordinal),
                $"live: node name contains new modelNum ({newName})");
            Check(newMesh.Length > 0, "live: rebuilt node has meshes");
            Check(newMesh != oldMesh, "live: mesh signature changed (geometry/material actually rebuilt)");
            Check(_controller.TryGetSpawnedModelTransform(0, out Vector3 afterPosition, out Vector3 afterRotation,
                      out Vector3 afterScale)
                  && Vec3Near(afterPosition, baselinePosition, 1e-3f)
                  && Vec3Near(afterRotation, baselineRotation, 1e-3f)
                  && Vec3Near(afterScale, baselineScale, 1e-3f),
                "live: transform preserved across the rebuild");
            Check(_controller.LoadedChunkCount == chunksBefore
                  && _controller.TotalChunkCount == totalBefore
                  && _controller.SpawnedOriginNodeCount == spawnedBefore,
                $"live: no map reload (chunks {_controller.LoadedChunkCount}/{totalBefore}, spawned " +
                $"{_controller.SpawnedOriginNodeCount})");

            // Undo while the property window is open: node rebuild + window field refresh.
            Check(_controller.OpenPropertyEditor(out _) && propertyEditor.IsOpen, "live: open window before undo");
            Check(propertyEditor.Snapshot is ModelSnapshot windowNew && windowNew.ModelNum == newModelNum,
                "live: window shows the rebuilt modelNum");
            Check(_controller.Undo(out _), "live: undo the model change");
            Check(document.TryReadModel(0, out ModelSnapshot undone) && undone.ModelNum == baseline.ModelNum,
                "live: undo restores modelNum in the document");
            bool undoInfo = _controller.TryGetSpawnedOriginNodeInfo(0, out ulong undoInstanceId, out string undoName,
                out string undoMesh);
            Check(undoInfo && undoInstanceId != newInstanceId, "live: undo rebuilds a different node instance");
            Check(undoName.Contains(baseline.ModelNum.ToString(), StringComparison.Ordinal),
                $"live: undo node name has the old modelNum ({undoName})");
            Check(undoMesh == oldMesh, "live: undo restores the original mesh signature");
            Check(propertyEditor.Snapshot is ModelSnapshot windowUndone && windowUndone.ModelNum == baseline.ModelNum,
                "live: property window refreshed after undo");
            Check(_controller.LoadedChunkCount == chunksBefore, "live: undo did not reload chunks");

            Check(_controller.Redo(out _), "live: redo the model change");
            Check(document.TryReadModel(0, out ModelSnapshot redone) && redone.ModelNum == newModelNum,
                "live: redo restores the new modelNum");
            Check(_controller.TryGetSpawnedOriginNodeInfo(0, out ulong redoInstanceId, out _, out string redoMesh)
                  && redoInstanceId != undoInstanceId
                  && redoMesh == newMesh,
                "live: redo rebuilds the node with the new mesh");
            Check(_controller.LoadedChunkCount == chunksBefore, "live: redo did not reload chunks");
            Check(_controller.Undo(out _), "live: undo back to baseline");
            if (propertyEditor.IsOpen) {
                propertyEditor.Cancel();
            }

            Check(document.TryReadModel(0, out ModelSnapshot backToBaseline)
                  && backToBaseline.ModelNum == baseline.ModelNum,
                "live: baseline restored after undo/redo round-trip");
        }

        // ---- MatNum change → in-place rebuild (best effort: needs a multi-look PMD) ----------
        ModelDefEntry? multiLook = null;
        int lookCount = 0;
        int probed = 0;
        for (int i = 0; i < ModelDefLoader.Count && probed < 24; i++) {
            ModelDefEntry? entry = ModelDefLoader.GetEntry(i);
            if (entry == null || string.IsNullOrEmpty(entry.PmdPath)) {
                continue;
            }

            probed++;
            try {
                PmdFile pmd = Cache.LoadPmd(entry.PmdPath);
                if (pmd.looks is { Length: > 1 }) {
                    multiLook = entry;
                    lookCount = pmd.looks.Length;
                    break;
                }
            } catch (Exception) {
                // not loadable: keep probing
            }
        }

        if (multiLook == null) {
            GD.Print("[SKIP] live: no PMD with lookCount>1 found in the first candidates; " +
                     "MatNum mesh-change assertion skipped");
        } else {
            GD.Print($"[map-editor] live matNum probe: model {multiLook.ModelNum} lookCount={lookCount}");
            var modelEdit = new ModelEdit {
                Position = baseline.Position,
                RotationDegrees = baseline.RotationDegrees,
                Scale = baseline.Scale,
                ModelNum = multiLook.ModelNum,
                MatNum = 0,
                Distance = baseline.Distance,
            };
            Check(_controller.ApplyModelProperties(0, modelEdit, out string multiMessage),
                $"live: switch to multi-look model {multiLook.ModelNum}");
            Check(_controller.TryGetSpawnedOriginNodeInfo(0, out ulong mat0Instance, out _, out string mat0Mesh),
                "live: multi-look node info (type 0)");
            var typeEdit = new ModelEdit {
                Position = baseline.Position,
                RotationDegrees = baseline.RotationDegrees,
                Scale = baseline.Scale,
                ModelNum = multiLook.ModelNum,
                MatNum = 1,
                Distance = baseline.Distance,
            };
            Check(_controller.ApplyModelProperties(0, typeEdit, out string typeMessage),
                "live: change Type (matNum 0→1) rebuilds");
            Check(_controller.TryGetSpawnedOriginNodeInfo(0, out ulong mat1Instance, out _, out string mat1Mesh),
                "live: multi-look node info (type 1)");
            Check(mat1Instance != mat0Instance, "live: MatNum change replaced the node instance");
            Check(mat1Mesh != mat0Mesh, "live: MatNum change changed the mesh/material signature");
            Check(_controller.LoadedChunkCount == chunksBefore, "live: MatNum change did not reload chunks");
            Check(document.TryReadModel(0, out ModelSnapshot typeDoc) && typeDoc.MatNum == 1,
                "live: document MatNum applied");
            Check(_controller.Undo(out _), "live: undo MatNum change");
            Check(_controller.Undo(out _), "live: undo multi-look model switch");
            Check(document.TryReadModel(0, out ModelSnapshot matBack)
                  && matBack.ModelNum == baseline.ModelNum
                  && matBack.MatNum == baseline.MatNum,
                "live: baseline restored after MatNum round-trip");
            _ = multiMessage;
            _ = typeMessage;
        }
    }

    static bool SnapshotsEqual(ModelSnapshot a, ModelSnapshot b) =>
        a.OriginIndex == b.OriginIndex && a.NodeIndex == b.NodeIndex
        && Vec3Near(a.Position, b.Position, 1e-5f)
        && Vec3Near(a.RotationDegrees, b.RotationDegrees, 1e-5f)
        && Vec3Near(a.Scale, b.Scale, 1e-5f)
        && a.ModelNum == b.ModelNum && a.MatNum == b.MatNum && a.Distance == b.Distance;

    static bool Vec3Near(Vec3 a, Vec3 b, float epsilon = 1e-4f) =>
        MathF.Abs(a.x - b.x) <= epsilon
        && MathF.Abs(a.y - b.y) <= epsilon
        && MathF.Abs(a.z - b.z) <= epsilon;

    static bool Vec3Near(Vector3 a, Vector3 b, float epsilon = 1e-4f) =>
        Mathf.Abs(a.X - b.X) <= epsilon
        && Mathf.Abs(a.Y - b.Y) <= epsilon
        && Mathf.Abs(a.Z - b.Z) <= epsilon;

    void Check(bool condition, string name) {
        _checks++;
        if (condition) {
            GD.Print($"  [ok] {name}");
            return;
        }

        _failures++;
        GD.Print($"  [FAIL] {name}");
    }

    static bool Near(float a, float b, float epsilon = 1e-4f) => MathF.Abs(a - b) <= epsilon;

    static byte[] ReadAllBytesSafe(string path) {
        try {
            return File.ReadAllBytes(path);
        } catch (Exception e) {
            GD.PushError($"MapEditorTest: read '{path}' failed: {e.Message}");
            return [];
        }
    }

    // ------------------------------------------------------------------ capture

    async Task CaptureAsync(string capturePath) {
        if (!capturePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) {
            capturePath += ".png";
        }

        int frames = 60;
        string? framesEnv = System.Environment.GetEnvironmentVariable(CaptureFramesEnv);
        if (!string.IsNullOrWhiteSpace(framesEnv) && int.TryParse(framesEnv.Trim(), out int parsedFrames)) {
            frames = Math.Max(1, parsedFrames);
        }

        if (DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase)) {
            GD.PushWarning("MapEditorTest: BUSDRIVER_EDITOR_CAPTURE needs a windowed run (--headless has no viewport image)");
            GetTree().Quit(1);
            return;
        }

        for (int i = 0; i < frames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(capturePath);
        GD.Print($"MapEditorTest capture: path={capturePath} error={error} " +
                 $"size={image.GetWidth()}x{image.GetHeight()}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }

    // ------------------------------------------------------------------ helpers

    static bool GetEnvFlag(string name) => System.Environment.GetEnvironmentVariable(name) == "1";
}
