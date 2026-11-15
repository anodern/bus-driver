using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core;
using Godot;
using GodotEnvironment = Godot.Environment;

namespace BusDriver.UI.VehicleSelect;

/// <summary>
/// Owns the isolated preview world and produces one static frame per selected vehicle.
///
/// <para><b>Isolation.</b> The preview has its own <see cref="SubViewport"/> and <see cref="World3D"/>:
/// its camera, lights, environment and ground never touch the gameplay scene, active camera, audio or
/// chunk streaming. The model is built by <see cref="VehiclePreviewBuilder"/> (visual stages only) and
/// is removed again once the frame has been captured, so browsing never leaves a drivable entity
/// behind.</para>
///
/// <para><b>Lifecycle.</b> Requests are debounced by 150 ms and carry a generation token. A late build
/// from an older selection is discarded instead of overwriting the newer frame, and closing/invalidating
/// the controller bumps the token so an in-flight request cannot write into a released view. Frames are
/// cached in a bounded LRU (24 entries), keyed by the canonical id plus the current mount generation.</para>
/// </summary>
public sealed partial class VehiclePreviewController : Node {
    /// <summary>Maximum number of cached single-frame thumbnails.</summary>
    public const int CacheCapacity = 24;

    /// <summary>Debounce before paying for a model build.</summary>
    public const double DebounceSeconds = 0.15;

    public enum PreviewState {
        Idle,
        Loading,
        Ready,
        Failed,
    }

    SubViewport? _viewport;
    Node3D? _world;
    Camera3D? _camera;
    Node3D? _model;
    TextureRect? _target;
    GodotEnvironment? _environment;

    readonly Dictionary<string, Texture2D> _cache = new(StringComparer.Ordinal);
    readonly List<string> _cacheOrder = new();

    string _mountStamp = "";
    string _currentId = "";
    string _pendingId = "";
    int _generation;
    bool _disposed;
    bool _cachePrimed;

    /// <summary>Preview frame texture, or null before the first successful build.</summary>
    public Texture2D? Texture { get; private set; }

    public PreviewState State { get; private set; } = PreviewState.Idle;

    /// <summary>Human-readable failure/placeholder reason ("" when ready/idle).</summary>
    public string Error { get; private set; } = "";

    /// <summary>Raised whenever <see cref="Texture"/>/<see cref="State"/>/<see cref="Error"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Number of cached frames (exposed for the self-test).</summary>
    public int CachedCount => _cache.Count;

    /// <summary>Id of the frame currently requested/rendered.</summary>
    public string CurrentId => _currentId;

    /// <summary>Camera used by the preview world (exposed for framing checks).</summary>
    public Camera3D? Camera => _camera;

    /// <summary>Assigns the UI texture slot that receives frames.</summary>
    public void Bind(TextureRect target) {
        _target = target;
        if (_target != null) {
            _target.Texture = Texture;
        }
    }

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        BuildWorld();
    }

    public override void _ExitTree() {
        _disposed = true;
        _generation++;
        ReleaseModel();
        _cache.Clear();
        _cacheOrder.Clear();
        Texture = null;
        Changed = null;
    }

    /// <summary>
    /// Requests a frame for <paramref name="entryId"/>. Cached frames are shown immediately; otherwise
    /// the request is debounced and built on the main thread (Godot nodes must not be created on a
    /// worker thread).
    /// </summary>
    public void Request(string entryId) {
        if (_disposed) {
            return;
        }
        string id = (entryId ?? "").Trim();
        if (id.Length == 0) {
            Cancel();
            return;
        }
        EnsureMountStamp();
        string key = CacheKey(id);
        int generation = ++_generation;
        _pendingId = id;
        _currentId = id;

        if (_cache.TryGetValue(key, out Texture2D? cached) && cached != null) {
            TouchCache(key);
            Texture = cached;
            State = PreviewState.Ready;
            Error = "";
            ApplyTexture();
            Notify();
            return;
        }

        State = PreviewState.Loading;
        Error = "";
        Texture = null;
        ApplyTexture();
        Notify();
        _ = BuildAfterDebounceAsync(id, key, generation);
    }

    /// <summary>Invalidates in-flight work and clears the displayed frame (does not clear the cache).</summary>
    public void Cancel() {
        _generation++;
        _pendingId = "";
        _currentId = "";
        State = PreviewState.Idle;
        Error = "";
        Texture = null;
        ReleaseModel();
        ApplyTexture();
        Notify();
    }

    /// <summary>Drops cached frames after a data/config reload.</summary>
    public void InvalidateCache() {
        _cache.Clear();
        _cacheOrder.Clear();
        _cachePrimed = false;
    }

    async Task BuildAfterDebounceAsync(string id, string key, int generation) {
        SceneTree? tree = GetTree();
        if (tree == null) {
            return;
        }
        await ToSignal(tree.CreateTimer(DebounceSeconds, processAlways: true, processInPhysics: false,
            ignoreTimeScale: true), SceneTreeTimer.SignalName.Timeout);
        if (_disposed || generation != _generation || !string.Equals(_pendingId, id, StringComparison.Ordinal)) {
            return;
        }

        ReleaseModel();
        VehiclePreviewBuildResult build = VehiclePreviewBuilder.Build(id);
        if (generation != _generation) {
            build.Root?.QueueFree();
            return;
        }
        if (!build.Ok || build.Root == null) {
            State = PreviewState.Failed;
            Error = build.Error.Length > 0 ? build.Error : "preview model could not be built";
            ApplyTexture();
            Notify();
            return;
        }

        Node3D root = build.Root;
        _model = root;
        _world!.AddChild(root);
        FrameCamera(build);

        // One-frame render: let the viewport update twice (mesh + materials), then capture and remove
        // the model. Re-rendering is intentionally stopped until the next selection.
        _viewport!.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        try {
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (_disposed || generation != _generation) {
                return;
            }
            Image? image = _viewport.GetTexture()?.GetImage();
            if (image == null || image.IsEmpty()) {
                State = PreviewState.Failed;
                Error = "the preview renderer produced an empty frame";
                ApplyTexture();
                Notify();
                return;
            }
            ImageTexture texture = ImageTexture.CreateFromImage(image);
            PutCache(key, texture);
            Texture = texture;
            State = PreviewState.Ready;
            Error = "";
        } catch (Exception e) {
            State = PreviewState.Failed;
            Error = $"preview render failed: {e.Message}";
        } finally {
            if (generation == _generation && !_disposed) {
                ReleaseModel();
                ApplyTexture();
                Notify();
            }
        }
    }

    void BuildWorld() {
        _viewport = new SubViewport {
            Name = "VehiclePreviewViewport",
            Size = new Vector2I(960, 540),
            OwnWorld3D = true,
            TransparentBg = false,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            ProcessMode = ProcessModeEnum.Always,
        };
        AddChild(_viewport);

        _world = new Node3D { Name = "VehiclePreviewWorld" };
        _viewport.AddChild(_world);

        _environment = new GodotEnvironment {
            BackgroundMode = GodotEnvironment.BGMode.Color,
            BackgroundColor = new Color(0.16f, 0.18f, 0.20f),
            AmbientLightSource = GodotEnvironment.AmbientSource.Color,
            AmbientLightColor = new Color(0.72f, 0.76f, 0.82f),
            AmbientLightEnergy = 0.55f,
            ReflectedLightSource = GodotEnvironment.ReflectionSource.Disabled,
            TonemapMode = GodotEnvironment.ToneMapper.Filmic,
            TonemapExposure = 1.0f,
        };
        _world.AddChild(new WorldEnvironment { Environment = _environment });

        var key = new DirectionalLight3D {
            Name = "PreviewKeyLight",
            RotationDegrees = new Vector3(-48f, -32f, 0f),
            LightEnergy = 1.35f,
            LightColor = new Color(1f, 0.97f, 0.92f),
            ShadowEnabled = false,
        };
        _world.AddChild(key);
        var fill = new DirectionalLight3D {
            Name = "PreviewFillLight",
            RotationDegrees = new Vector3(-22f, 150f, 0f),
            LightEnergy = 0.45f,
            LightColor = new Color(0.78f, 0.86f, 1f),
            ShadowEnabled = false,
        };
        _world.AddChild(fill);

        _camera = new Camera3D {
            Name = "PreviewCamera",
            Fov = 36f,
            Near = 0.1f,
            Far = 400f,
            Current = true,
        };
        _world.AddChild(_camera);
    }

    void FrameCamera(VehiclePreviewBuildResult build) {
        if (_camera == null) {
            return;
        }
        Aabb bounds = build.HasBounds
            ? build.Bounds
            : new Aabb(new Vector3(-1.5f, 0f, -3f), new Vector3(3f, 3f, 6f));
        Vector3 center = bounds.GetCenter();
        Vector3 size = bounds.Size;
        float radius = Mathf.Max(size.Length() * 0.5f, 1.2f);
        float distance = radius / Mathf.Tan(Mathf.DegToRad(_camera.Fov * 0.5f)) * 1.15f;
        // Front-right three-quarter (project vehicles: +Z = front, physics right = -X).
        Vector3 direction = new Vector3(-0.78f, 0.42f, 1.05f).Normalized();
        Vector3 target = center + new Vector3(0f, size.Y * 0.02f, 0f);
        _camera.LookAtFromPosition(target + direction * distance, target, Vector3.Up);

        AddGround(bounds);
    }

    void AddGround(Aabb bounds) {
        if (_world == null) {
            return;
        }
        Vector3 center = bounds.GetCenter();
        float y = bounds.Position.Y - 0.01f;
        var existing = _world.GetNodeOrNull<MeshInstance3D>("PreviewGround");
        if (existing == null) {
            var ground = new MeshInstance3D {
                Name = "PreviewGround",
                Mesh = new PlaneMesh { Size = new Vector2(40f, 40f) },
                Position = new Vector3(center.X, y, center.Z),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            var material = new StandardMaterial3D {
                AlbedoColor = new Color(0.23f, 0.24f, 0.26f),
                Roughness = 0.92f,
                Metallic = 0f,
            };
            ground.MaterialOverride = material;
            _world.AddChild(ground);
        } else {
            existing.Position = new Vector3(center.X, y, center.Z);
        }
    }

    void ReleaseModel() {
        if (_model != null) {
            if (GodotObject.IsInstanceValid(_model)) {
                _model.QueueFree();
            }
            _model = null;
        }
    }

    void ApplyTexture() {
        if (_target != null && GodotObject.IsInstanceValid(_target)) {
            _target.Texture = Texture;
            _target.Visible = Texture != null;
        }
    }

    void Notify() {
        try {
            Changed?.Invoke();
        } catch (Exception e) {
            GD.PushWarning($"[ui-vehicle] preview Changed subscriber threw: {e.Message}");
        }
    }

    void EnsureMountStamp() {
        if (_cachePrimed) {
            return;
        }
        _cachePrimed = true;
        _mountStamp = GamePaths.MountInfo == null
            ? "nomount"
            : string.Join("|", GamePaths.MountInfo.LayerDescriptions);
    }

    string CacheKey(string id) => id + "@" + _mountStamp;

    void PutCache(string key, Texture2D texture) {
        if (_cache.ContainsKey(key)) {
            _cache[key] = texture;
            TouchCache(key);
            return;
        }
        _cache[key] = texture;
        _cacheOrder.Add(key);
        while (_cacheOrder.Count > CacheCapacity) {
            string evicted = _cacheOrder[0];
            _cacheOrder.RemoveAt(0);
            _cache.Remove(evicted);
        }
    }

    void TouchCache(string key) {
        _cacheOrder.Remove(key);
        _cacheOrder.Add(key);
    }
}
