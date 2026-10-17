using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Dev harness for the <b>Mover</b> animation path: loads the animated slots straight from
/// <c>def/world/mover.def</c> and plays their <c>.pma</c> animations side by side, so the
/// "does the animation actually play" question can be answered by eye in the editor — no MBD map,
/// no driving required.
///
/// <para>Why movers: the shipped <c>map/bus1.mbd</c> contains <b>zero</b> <c>0x0F</c> AnimatedModel
/// origins, so Movers (and vehicle doors/wipers) are the live consumers of the <c>.pma</c> format.
/// The animated slots are <c>mover7</c> (helicopter rotor), <c>mover9</c>/<c>mover10</c> (crane arms),
/// <c>mover12</c>/<c>mover13</c> (signs) and <c>mover14</c> (flags).</para>
///
/// <para><b>How to read the result.</b> Each mover gets a label with its slot/PMD/PMA and a live
/// <c>maxBoneRotDev</c> figure = the largest deviation of any rig bone from the identity rotation
/// (<c>1 − |q.w|</c>). If that number is above ~0 and <b>changes over time</b>, the <c>.pma</c>
/// channels are driving the bones. The same line is printed to the Output panel once per second, so
/// the animation can be verified numerically as well as visually.</para>
///
/// <para>Format evidence: header + 56-byte records +
/// bind-group vertex binding.</para>
///
/// <para>Controls: left-drag = orbit, mouse wheel = zoom, <c>R</c> = replay, <c>Space</c> = pause.</para>
/// </summary>
public partial class MoverAnimTestScene : Node3D {
    /// <summary>Animated slots declared in <c>def/world/mover.def</c>.</summary>
    [Export] public int[] Slots = [7, 9, 10, 12, 13, 14];

    /// <summary>Horizontal distance between the spawned movers.</summary>
    [Export] public float Spacing = 14f;

    /// <summary>Initial orbit distance of the inspection camera.</summary>
    [Export] public float CameraDistance = 46f;

    /// <summary>Also show slots that declare no <c>.pma</c> (they stay static).</summary>
    [Export] public bool IncludeStaticSlots;

    /// <summary>Print one status line per mover per second to the Output panel.</summary>
    [Export] public bool LogStatus = true;

    /// <summary>
    /// Watch one Mover <b>origin</b> from <c>map/bus1.mbd</c> instead of the <c>mover.def</c> slots
    /// (<c>BUSDRIVER_MOVER_ORIGIN=&lt;index&gt;</c>, e.g. 4700 = the round-trip airliner). It is built
    /// directly — no chunk streaming — so it never unloads while it flies its whole route, which is how a
    /// round trip (turnaround at both ends) can actually be watched.
    /// </summary>
    [Export] public uint WatchMoverOrigin = uint.MaxValue;

    sealed class MoverEntry {
        public int Slot;
        public string PmdPath = "";
        public string PmaPath = "";
        public int BoneCount;
        public Node3D? Root;
        public PmaAnimationPlayer? Player;

        /// <summary>Last sampled bone pose, keyed by instance id, for the per-second motion delta.</summary>
        public readonly Dictionary<ulong, (Quaternion Rotation, Vector3 Position)> LastBonePoses = [];
    }

    readonly List<MoverEntry> _entries = [];
    Label? _hud;
    Camera3D? _camera;
    Vector3 _focus;
    float _yaw = 0.6f;
    float _pitch = -0.22f;
    float _distance = 46f;
    float _statusTimer;
    bool _paused;

    // Debug aid: set BUSDRIVER_CAPTURE=<png path> to render a few frames, save a screenshot and quit.
    // Headless runs cannot render, so this is the only way to check visibility automatically.
    string _capturePath = "";
    int _framesSeen;

    public override void _Ready() {
        _distance = CameraDistance;
        _capturePath = OS.GetEnvironment("BUSDRIVER_CAPTURE");
        string watch = OS.GetEnvironment("BUSDRIVER_MOVER_ORIGIN");
        if (uint.TryParse(watch, out uint watched)) {
            WatchMoverOrigin = watched;
        }

        // Watching a 5 km route takes ~106 s per leg; a time scale makes the turnaround observable quickly.
        string scale = OS.GetEnvironment("BUSDRIVER_MOVER_TIMESCALE");
        if (float.TryParse(scale, System.Globalization.CultureInfo.InvariantCulture, out float timescale)
            && timescale > 0f) {
            Engine.TimeScale = timescale;
            GD.Print($"MoverAnimTest: time scale {timescale}x");
        }

        try {
            if (!GamePaths.ValidateBase(out string message)) {
                GD.PushError($"MoverAnimTest: game data unavailable — {message}");
            }
        } catch (Exception e) {
            GD.PushError($"MoverAnimTest: game data check failed — {e.Message}");
        }

        Vehicle.VehicleTestWorld.BuildEnvironment(this);
        if (WatchMoverOrigin != uint.MaxValue) {
            WatchMapMover(WatchMoverOrigin);
        } else {
            SpawnMovers();
        }

        BuildCamera();
        BuildHud();
    }

    MoverOriginHandler.MoverPathNode? _watched;
    uint _watchedOrigin;
    string _watchedModel = "";

    /// <summary>
    /// Builds one MBD Mover origin directly (model + <c>.pma</c> + its MBD route) and frames the whole route,
    /// so a long route can be observed without the chunk streamer unloading it mid-flight.
    /// </summary>
    void WatchMapMover(uint originIndex) {
        MbdFile mbd;
        try {
            mbd = new MbdFile("/map/bus1.mbd");
        } catch (Exception e) {
            GD.PushError($"MoverAnimTest: bus1.mbd failed — {e.Message}");
            return;
        }

        if (originIndex >= mbd.origins.Length || mbd.origins[originIndex] is not MbdFile.Mover mover) {
            GD.PushError($"MoverAnimTest: origin {originIndex} is not a Mover");
            return;
        }

        MoverDefLoader.MoverDef? def = MoverDefLoader.Load().Get(mover.moverNum);
        if (def == null || !def.IsUsed) {
            GD.PushError($"MoverAnimTest: mover{mover.moverNum} has no model in mover.def");
            return;
        }

        PmgBoneTable? bones = def.HasAnimation ? TryLoadBones(def.PmdPath) : null;
        Node3D model = PmgMeshBuilder.Build(def.PmdPath, 0, null, false, true, bones);

        bool follow = (mover.flag & (uint)MbdFile.Mover.Flag.FollowDir) != 0;
        bool curve = (mover.flag & (uint)MbdFile.Mover.Flag.UseCurve) != 0;
        bool bounce = (mover.flag & (uint)MbdFile.Mover.Flag.BounceAtEnd) != 0;

        var node = new MoverOriginHandler.MoverPathNode {
            Name = $"watched_mover_{originIndex}_{mover.moverNum}",
            MoverNumber = mover.moverNum,
            FollowDirection = follow,
        };
        node.AddChild(model);

        var points = new List<Vec3>();
        foreach (uint index in mover.nodeIndexs) {
            if (index < mbd.nodes.Length) {
                points.Add(mbd.nodes[index].position);
            }
        }

        node.Configure(MoverPath.FromMoverRecord(
            mover.moverNum, points.ToArray(), mover.tangents, mover.speed, mover.delay, curve, bounce));
        AddChild(node);

        if (def.HasAnimation) {
            PmaAnimationPlayer.TryAttach(model, def.PmaPath, loop: true,
                logScope: $"MoverAnimTest watched {originIndex}", pmgPath: def.PmdPath);
        }

        _watched = node;
        _watchedOrigin = originIndex;
        _watchedModel = def.PmdPath;

        // Frame the route from the side so a whole round trip happens inside the view.
        Vector3 min = FsVec.ToGodot(points[0]);
        Vector3 max = min;
        foreach (Vec3 point in points) {
            Vector3 p = FsVec.ToGodot(point);
            min = min.Min(p);
            max = max.Max(p);
        }

        _focus = ((min + max) * 0.5f) + new Vector3(0f, 10f, 0f);
        _distance = MathF.Max((max - min).Length() * 0.9f, 60f);
        _pitch = -0.25f;
        _yaw = 0.8f;

        GD.Print($"MoverAnimTest: watching origin {originIndex} (mover{mover.moverNum} '{def.PmdPath}') " +
                 $"nodes={mover.nodeCount} speed={mover.speed:F2} " +
                 $"flags={DescribeMoverFlags(mover)} view={_distance:F0} m");    }

    static string DescribeMoverFlags(MbdFile.Mover mover) => string.Join('|', new[] {
        (mover.flag & (uint)MbdFile.Mover.Flag.UseCurve) != 0 ? "UseCurve" : "",
        (mover.flag & (uint)MbdFile.Mover.Flag.FollowDir) != 0 ? "FollowDir" : "",
        (mover.flag & (uint)MbdFile.Mover.Flag.BounceAtEnd) != 0 ? "BounceAtEnd" : "",
        (mover.flag & (uint)MbdFile.Mover.Flag.ActiveDay) != 0 ? "ActiveDay" : "",
        (mover.flag & (uint)MbdFile.Mover.Flag.ActiveNight) != 0 ? "ActiveNight" : "",
    }).Trim('|');

    void SpawnMovers() {
        MoverDefLoader table;
        try {
            table = MoverDefLoader.Load();
        } catch (Exception e) {
            GD.PushError($"MoverAnimTest: '{MoverDefLoader.DefaultPath}' failed — {e.Message}");
            return;
        }

        GD.Print($"MoverAnimTest: mover.def {table.Movers.Length} slots, " +
                 $"{table.UsedCount} used, {table.AnimatedCount} animated");

        int placed = 0;
        foreach (int slot in Slots) {
            MoverDefLoader.MoverDef? def = table.Get(slot);
            if (def == null || !def.IsUsed) {
                GD.PushWarning($"MoverAnimTest: mover{slot} is unused in mover.def");
                continue;
            }

            if (!IncludeStaticSlots && !def.HasAnimation) {
                GD.Print($"MoverAnimTest: mover{slot} '{def.PmdPath}' has no .pma — skipped (enable IncludeStaticSlots)");
                continue;
            }

            PmgBoneTable? bones = def.HasAnimation ? TryLoadBones(def.PmdPath) : null;
            Node3D model;
            try {
                model = PmgMeshBuilder.Build(def.PmdPath, 0, null, false, true, bones);
            } catch (Exception e) {
                GD.PushError($"MoverAnimTest: building '{def.PmdPath}' failed — {e.Message}");
                continue;
            }

            var root = new Node3D {
                Name = $"mover{slot}",
                Position = new Vector3(placed * Spacing, 0f, 0f),
            };
            AddChild(root);
            root.AddChild(model);

            var entry = new MoverEntry {
                Slot = slot,
                PmdPath = def.PmdPath,
                PmaPath = def.PmaPath,
                BoneCount = bones?.Count ?? 0,
                Root = root,
            };

            if (def.HasAnimation) {
                entry.Player = PmaAnimationPlayer.TryAttach(
                    model, def.PmaPath, loop: true,
                    logScope: $"MoverAnimTest mover{slot}", pmgPath: def.PmdPath);
                if (entry.Player == null) {
                    GD.PushWarning($"MoverAnimTest: mover{slot} '{def.PmaPath}' could not be attached");
                }
            }

            AddLabel(root, entry);
            _entries.Add(entry);
            placed++;
        }

        _focus = new Vector3(Mathf.Max(0, placed - 1) * Spacing * 0.5f, 6f, 0f);

        // Capture aid: focus the camera on one mover (BUSDRIVER_CAPTURE_FOCUS=<slot>).
        string focus = OS.GetEnvironment("BUSDRIVER_CAPTURE_FOCUS");
        if (int.TryParse(focus, out int focusSlot)) {
            foreach (MoverEntry candidate in _entries) {
                if (candidate.Slot == focusSlot && candidate.Root != null) {
                    _focus = candidate.Root.Position + new Vector3(0f, 10.5f, 0f);
                    _distance = 10f;
                    _pitch = 0.02f;
                    break;
                }
            }
        }

        GD.Print($"MoverAnimTest: spawned {_entries.Count} mover(s), " +
                 $"{_entries.Count(e => e.Player != null)} with an animation");
    }

    static PmgBoneTable? TryLoadBones(string pmdPath) {
        string pmgPath = pmdPath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)
            ? pmdPath[..^4] + ".pmg"
            : pmdPath + ".pmg";
        try {
            PmgBoneTable bones = PmgBoneTable.Load(pmgPath);
            return bones.Count > 0 ? bones : null;
        } catch (Exception e) {
            GD.PushWarning($"MoverAnimTest: bone table '{pmgPath}' failed — {e.Message}");
            return null;
        }
    }

    void AddLabel(Node3D root, MoverEntry entry) {
        var label = new Label3D {
            Name = "Label",
            Text = $"mover{entry.Slot}\n{PmdPathName(entry.PmdPath)}\n{PmdPathName(entry.PmaPath)}\nbones={entry.BoneCount}",
            Position = new Vector3(0f, 11f, 0f),
            FontSize = 96,
            OutlineSize = 16,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            NoDepthTest = true,
        };
        root.AddChild(label);
    }

    static string PmdPathName(string path) =>
        string.IsNullOrEmpty(path) ? "-" : path[(path.LastIndexOf('/') + 1)..];

    void BuildCamera() {
        _camera = new Camera3D { Name = "InspectionCamera", Current = true };
        AddChild(_camera);
        UpdateCamera();
    }

    void UpdateCamera() {
        if (_camera == null) {
            return;
        }

        var direction = new Vector3(
            Mathf.Cos(_pitch) * Mathf.Sin(_yaw),
            Mathf.Sin(_pitch),
            Mathf.Cos(_pitch) * Mathf.Cos(_yaw));
        _camera.Position = _focus + direction * _distance;
        _camera.LookAt(_focus, Vector3.Up);
    }

    void BuildHud() {
        var layer = new CanvasLayer { Name = "Hud" };
        AddChild(layer);

        _hud = new Label {
            Name = "Status",
            Position = new Vector2(12f, 10f),
            Text = "MoverAnimTest",
        };
        // A readable overlay against the grey test ground.
        _hud.AddThemeColorOverride("font_color", new Color(1f, 1f, 1f));
        _hud.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f));
        _hud.AddThemeConstantOverride("outline_size", 4);
        _hud.AddThemeFontSizeOverride("font_size", 14);
        layer.AddChild(_hud);
        RefreshHud();
    }

    public override void _Process(double delta) {
        if (!string.IsNullOrEmpty(_capturePath)) {
            _framesSeen++;
            if (_framesSeen == 120) {
                Image image = GetViewport().GetTexture().GetImage();
                Error error = image.SavePng(_capturePath);
                GD.Print($"MoverAnimTest: screenshot '{_capturePath}' (err={error}, {image.GetWidth()}x{image.GetHeight()})");
                GetTree().Quit();
                return;
            }
        }

        _statusTimer += (float)delta;
        if (_statusTimer < 1f) {
            return;
        }

        _statusTimer = 0f;
        RefreshHud();
    }

    void RefreshHud() {
        if (_hud == null) {
            return;
        }

        var lines = new List<string> {
            "MoverAnimTest — mover.def 动画播放验证",
            "左键拖拽=旋转  滚轮=缩放  R=重播  Space=暂停",
            "rot(1s) / pos(1s) = 每根骨骼相对上一次采样的旋转/位移变化之和（>0 即动画在驱动骨骼）",
            "",
        };

        if (_entries.Count == 0) {
            lines.Add("没有加载到任何 mover —— 检查 GameBootstrap 是否挂载了 base/，或 Slots 是否有效。");
        }

        // One sample per entry per refresh: Motion() updates the previous-rotation cache, so calling it
        // twice in the same frame would always report ~0 for the second call.
        var logged = new List<string>();
        foreach (MoverEntry entry in _entries) {
            if (entry.Player == null) {
                lines.Add($"mover{entry.Slot,-3} {PmdPathName(entry.PmdPath),-18} 静态（无 .pma）");
                continue;
            }

            PmaAnimationPlayer player = entry.Player;
            string motion = Motion(entry);
            (int instances, long triangles, int vertices, int nonFinite, float aabbSize, int visible, int tiny) = MeshStats(entry);
            string meshInfo = $"meshes={instances} tris={triangles} verts={vertices} " +
                              $"nan={nonFinite} aabb={aabbSize:F2} visible={visible}/{instances}" +
                              (tiny > 0 ? $" TINY_OR_NAN={tiny}" : "") + AabbDebug(entry);
            Animation? clip = player.Player.GetAnimation(PmaAnimationPlayer.AnimationName);
            lines.Add(
                $"mover{entry.Slot,-3} {PmdPathName(entry.PmdPath),-18} {PmdPathName(entry.PmaPath),-18} " +
                $"frames={player.Pma.Frames,-4} length={player.Pma.Duration,6:F2}s " +
                $"bones={entry.BoneCount}/{player.RigBoneCount} {meshInfo} {motion}");
            logged.Add(
                $"MoverAnimTest mover{entry.Slot}: tracks={clip?.GetTrackCount() ?? -1} " +
                $"playing={player.Player.IsPlaying()} t={player.Player.CurrentAnimationPosition:F2}/" +
                $"{player.Player.CurrentAnimationLength:F2} {meshInfo} {motion}");
        }

        lines.Add("");
        if (_watched?.Path is { } watched) {
            // Watching a real map mover: report where it is, which way its nose points and whether it has
            // turned around. `direction` flipping between +1 and -1 is the round trip (BounceAtEnd).
            float yaw = Mathf.RadToDeg(Mathf.Atan2(-watched.Forward.x, -watched.Forward.z));
            Vector3 p = _watched.Position;
            string line = $"watched origin {_watchedOrigin} (mover{_watched.MoverNumber} {PmdPathName(_watchedModel)}) " +
                          $"pos=({p.X:F0},{p.Y:F0},{p.Z:F0}) yaw={yaw:F1} direction={watched.Direction:+#;-#;0} " +
                          $"legs={watched.Legs} along={watched.Distance:F0}/{watched.PathLength:F0}";
            lines.Add(line);
            if (LogStatus) {
                GD.Print($"MoverAnimTest {line}");
            }
        }

        lines.Add(_paused
            ? "paused=True —— 已暂停，rot/pos 恒为 0 属正常；按 Space 继续后再看这两个数"
            : "paused=False");
        _hud.Text = string.Join('\n', lines);

        if (LogStatus) {
            foreach (string line in logged) {
                GD.Print(line);
            }
        }
    }

    /// <summary>
    /// Mesh instances and drawn triangles under the mover. With real skinning this must be one instance
    /// per source mesh and exactly the source triangle count; the earlier rigid segmentation emitted one
    /// copy of every straddling triangle per bone, which is what fanned the flags out into layers.
    /// </summary>
    /// <summary>
    /// Mesh AABB and array types of the first instance. Both matter for visibility: a mesh whose AABB
    /// is zero (which happens when the surface arrays are handed to Godot as untyped <c>Array</c>s
    /// instead of packed ones) is culled and renders as nothing.
    /// </summary>
    static string AabbDebug(MoverEntry entry) {
        if (entry.Root == null) {
            return "";
        }

        return Find(entry.Root) ?? "";

        static string? Find(Node parent) {
            foreach (Node child in parent.GetChildren()) {
                if (child is MeshInstance3D instance && instance.Mesh != null) {
                    string types = "-";
                    if (instance.Mesh is ArrayMesh am && am.GetSurfaceCount() > 0) {
                        Godot.Collections.Array a = am.SurfaceGetArrays(0);
                        types = $"{a[(int)Mesh.ArrayType.Vertex].VariantType}/{a[(int)Mesh.ArrayType.Index].VariantType}";
                    }

                    return $" meshAabb={instance.Mesh.GetAabb().Size.Length():F1} types={types}";
                }

                string? nested = Find(child);
                if (nested != null) {
                    return nested;
                }
            }

            return null;
        }
    }

    static (int Instances, long Triangles, int Vertices, int NonFinite, float AabbSize, int Visible, int Tiny) MeshStats(MoverEntry entry) {
        int instances = 0;
        long triangles = 0;
        int vertices = 0;
        int nonFinite = 0;
        int visible = 0;
        int tiny = 0;
        float aabbSize = 0f;
        if (entry.Root == null) {
            return (0, 0, 0, 0, 0f, 0, 0);
        }

        Walk(entry.Root);
        return (instances, triangles, vertices, nonFinite, aabbSize, visible, tiny);

        void Walk(Node parent) {
            foreach (Node child in parent.GetChildren()) {
                if (child is MeshInstance3D instance && instance.Mesh != null) {
                    instances++;
                    if (instance.Visible) {
                        visible++;
                    }

                    Aabb box = instance.GetAabb();
                    float size = MathF.Max(box.Size.X, MathF.Max(box.Size.Y, box.Size.Z));
                    aabbSize = MathF.Max(aabbSize, size);
                    if (!float.IsFinite(size) || size < 1e-3f) {
                        tiny++;
                    }

                    for (int surface = 0; surface < instance.Mesh.GetSurfaceCount(); surface++) {
                        long length = 0;
                        if (instance.Mesh is ArrayMesh arrayMesh) {
                            Godot.Collections.Array arrays = arrayMesh.SurfaceGetArrays(surface);
                            Variant indices = arrays[(int)Mesh.ArrayType.Index];
                            length = indices.VariantType == Variant.Type.PackedInt32Array
                                ? indices.AsInt32Array().Length
                                : 0;
                            Vector3[] points = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                            if (length == 0) {
                                length = points.Length;
                            }

                            vertices += points.Length;
                            foreach (Vector3 point in points) {
                                if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z)) {
                                    nonFinite++;
                                }
                            }
                        }

                        triangles += length / 3;
                    }
                }

                Walk(child);
            }
        }
    }

    /// <summary>
    /// Proves the animation is actually driving the rig. <c>maxDev</c> alone is not enough: a bone whose
    /// <i>bind</i> rotation is large dominates it forever, so the decisive figure is
    /// <c>motion</c> = the per-second change of every bone's rotation
    /// (<c>1 − |dot(q_prev, q_now)|</c>, summed). It is 0 when nothing moves and grows with movement.
    /// </summary>
    static string Motion(MoverEntry entry) {
        Node3D? rig = entry.Player?.Rig;
        if (rig == null) {
            return "rig=none";
        }

        float worst = 0f;
        float rotation = 0f;
        float translation = 0f;
        string bone = "-";
        int count = 0;

        Walk(rig);
        return $"bones={count} maxRotDev={worst:F4}@{bone} rot(1s)={rotation:F4} pos(1s)={translation:F3}m";

        void Walk(Node parent) {
            foreach (Node child in parent.GetChildren()) {
                if (child is Node3D node) {
                    string name = node.Name.ToString();
                    // Bones only: the split mesh nodes are named "mesh_bone{i}" and would double-count.
                    if (name.StartsWith(PmaAnimationPlayer.BoneNodePrefix, StringComparison.Ordinal)) {
                        count++;
                        Quaternion q = node.Quaternion;
                        Vector3 p = node.Position;
                        float deviation = 1f - Mathf.Abs(q.W);
                        if (deviation > worst) {
                            worst = deviation;
                            bone = name;
                        }

                        ulong id = node.GetInstanceId();
                        if (entry.LastBonePoses.TryGetValue(id, out (Quaternion Rotation, Vector3 Position) previous)) {
                            rotation += 1f - Mathf.Abs(previous.Rotation.Dot(q));
                            translation += (previous.Position - p).Length();
                        }

                        entry.LastBonePoses[id] = (q, p);
                    }
                }

                Walk(child);
            }
        }
    }

    public override void _UnhandledInput(InputEvent @event) {
        switch (@event) {
            case InputEventMouseMotion motion when (motion.ButtonMask & MouseButtonMask.Left) != 0:
                _yaw -= motion.Relative.X * 0.005f;
                _pitch = Mathf.Clamp(_pitch - motion.Relative.Y * 0.005f, -1.35f, 1.35f);
                UpdateCamera();
                break;

            case InputEventMouseButton { Pressed: true } button:
                if (button.ButtonIndex == MouseButton.WheelUp) {
                    _distance = Mathf.Max(6f, _distance * 0.9f);
                    UpdateCamera();
                } else if (button.ButtonIndex == MouseButton.WheelDown) {
                    _distance = Mathf.Min(400f, _distance * 1.1f);
                    UpdateCamera();
                }

                break;

            case InputEventKey { Pressed: true, Echo: false } key:
                if (key.Keycode == Key.R) {
                    ReplayAll();
                } else if (key.Keycode == Key.Space) {
                    TogglePause();
                }

                break;
        }
    }

    void ReplayAll() {
        foreach (MoverEntry entry in _entries) {
            if (entry.Player == null) {
                continue;
            }

            entry.Player.Player.Stop();
            entry.Player.Player.Play(PmaAnimationPlayer.AnimationName);
        }

        GD.Print("MoverAnimTest: replayed all animations");
        RefreshHud();
    }

    void TogglePause() {
        _paused = !_paused;
        foreach (MoverEntry entry in _entries) {
            if (entry.Player != null) {
                // Godot 4's AnimationPlayer has no `paused`; speed 0 freezes it in place.
                entry.Player.Player.SpeedScale = _paused ? 0f : 1f;
                // Drop the pose cache: otherwise the first sample after resuming compares against a
                // frozen pose and reports a huge, meaningless delta.
                entry.LastBonePoses.Clear();
            }
        }

        GD.Print($"MoverAnimTest: paused={_paused}");
        RefreshHud();
    }
}
