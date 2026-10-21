using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>
/// The Godot face of <see cref="PmgSkinnedMesh"/>: <b>one</b> <see cref="MeshInstance3D"/> per source PMG
/// mesh, CPU-skinned every frame from the model's bone rig.
///
/// <para><b>What it replaces.</b> <see cref="PmgMeshBuilder"/> used to cut every bound mesh into one
/// <see cref="MeshInstance3D"/> per bone and parent each piece to that bone's node. For a rigid part that
/// is exact, but a soft part that spans bones (the flag cloth) snapped each piece onto its own bone and
/// visibly separated into layers. Here the mesh stays whole, is parented to the model root's mesh node,
/// and its vertices are blended across the bones the PMG bind table names — so a triangle spanning two
/// bones deforms continuously instead of tearing.</para>
///
/// <para><b>Pose source.</b> The node transforms of the bone rig the loader built
/// (<c>PmaRig/Bone{i}</c>, the same nodes the <c>.pma</c> <see cref="AnimationPlayer"/> drives and
/// <see cref="PmaAnimationPlayer.TryAttach"/> adopts) are composed into a model-space matrix per bone —
/// exactly what <see cref="PmgMeshBuilder"/>'s frame-0 check verifies, so interpolation, one-shot
/// playback, seeking and <see cref="PmaAnimationPlayer.TryApplyFrame"/> all keep working without
/// re-implementing Godot's interpolation. When the rig is missing or freed the bind pose is used, which
/// reproduces the source geometry.</para>
///
/// <para><b>Cost.</b> CPU LBS over the shipped animated meshes (210…1366 vertices each) plus an
/// <see cref="ArrayMesh"/> rebuild only when the pose actually changed. Godot's own GPU skinning
/// (<see cref="Skeleton3D"/> + <see cref="Skin"/>) was rejected because it cannot be exercised by the
/// engine-free smoke probe, which is where the "weighted reference" acceptance figure is asserted.</para>
/// </summary>
public sealed partial class PmgSkinnedMeshInstance : MeshInstance3D {
    /// <summary>Runs late in the frame so the <see cref="AnimationPlayer"/> has already written the rig.</summary>
    public const int PoseProcessPriority = 1000;

    readonly PmgSkinnedMesh _skin;
    readonly PmgBoneTable _bones;
    readonly Node3D?[] _boneNodes;
    readonly Node3D _root;
    readonly bool _flipZ;

    readonly PmgMat4[] _poseMatrices;
    readonly PmgMat4[] _bindPoseMatrices;
    readonly float[] _lastPose; // 12 floats per bone, for change detection

    readonly ArrayMesh _arrayMesh = new();
    readonly Godot.Collections.Array _arrays = new();

    readonly Vector3[] _vertices;
    readonly Vector3[] _normals;
    readonly Vector2[] _uvs;
    readonly Color[] _colors;
    readonly int[] _indices;

    bool _forceUpdate = true;
    static bool? _trace;

    /// <summary>Set <c>BUSDRIVER_SKIN_TRACE=1</c> to log pose updates and the observed deformation.</summary>
    static bool TraceEnabled => _trace ??= OS.GetEnvironment("BUSDRIVER_SKIN_TRACE") == "1";

    /// <summary>Largest distance any vertex has moved from its bind-pose position (diagnostics).</summary>
    public float MaxDisplacementFromBind { get; private set; }

    /// <summary>
    /// Largest vertex displacement of the <b>current</b> pose from the bind pose (diagnostics; unlike
    /// <see cref="MaxDisplacementFromBind"/> this shrinks again when the pose returns to the bind pose).
    /// </summary>
    public float CurrentPoseMaxDisplacement { get; private set; }

    /// <summary>The engine-free LBS evaluator this instance renders.</summary>
    public PmgSkinnedMesh Skin => _skin;

    /// <summary>Frames on which the pose actually changed and the mesh was rebuilt (diagnostics).</summary>
    public long PoseUpdateCount { get; private set; }

    /// <summary>Frames whose pose was identical to the previous one, so no rebuild happened.</summary>
    public long PoseSkipCount { get; private set; }

    /// <summary>
    /// AABB size of the <see cref="ArrayMesh"/> right after the constructor's single
    /// <c>AddSurfaceFromArrays</c>, before any <c>ClearSurfaces</c> cycle. Diagnostic only: it tells
    /// whether the zero mesh AABB comes from the re-add cycle or from the add call itself.
    /// </summary>
    public float InitialMeshAabbSize { get; private set; }

    PmgSkinnedMeshInstance(
        PmgFile.Mesh mesh,
        PmgBoneTable bones,
        Node3D?[] boneNodes,
        Node3D root,
        bool flipZ,
        Material? material) {
        Name = "mesh";
        _skin = new PmgSkinnedMesh(mesh, bones);
        _bones = bones;
        _boneNodes = boneNodes;
        _root = root;
        _flipZ = flipZ;

        _poseMatrices = new PmgMat4[bones.Count];
        _bindPoseMatrices = new PmgMat4[bones.Count];
        for (int b = 0; b < bones.Count; b++) {
            _bindPoseMatrices[b] = bones.ModelFrames[b];
        }
        _lastPose = new float[bones.Count * 12];

        _vertices = new Vector3[_skin.VertexCount];
        _normals = new Vector3[_skin.VertexCount];
        _uvs = new Vector2[_skin.VertexCount];
        for (int v = 0; v < _skin.VertexCount; v++) {
            Vec2 uv = _skin.Uvs[v];
            _uvs[v] = new Vector2(uv.x, -uv.y);
        }

        // 蒙皮顶点就是源网格顶点（PmgSkinnedMesh 按源顺序 1:1 克隆，本文件也不裁剪/重映射），
        // 所以源顶点色可直接按下标拷贝；网格没有颜色数据时退化为白色。
        _colors = PmgMeshBuilder.BuildVertexColors(mesh, _skin.VertexCount);

        _indices = new int[_skin.Indices.Length];
        Array.Copy(_skin.Indices, _indices, _indices.Length);
        if (flipZ) {
            // Mirrored model: reverse the winding so the triangles keep facing outward.
            for (int i = 0; i + 2 < _indices.Length; i += 3) {
                (_indices[i + 1], _indices[i + 2]) = (_indices[i + 2], _indices[i + 1]);
            }
        }

        _arrays.Resize((int)Mesh.ArrayType.Max);
        SyncArrays();

        if (material != null) {
            MaterialOverride = material;
        }

        Mesh = _arrayMesh;
        ProcessPriority = PoseProcessPriority;

        // Start at the bind pose: the source geometry, correct before the first _Process and correct for
        // a model whose animation is never attached.
        _skin.ApplyPose(null);
        WritePose();
        InitialMeshAabbSize = _arrayMesh.GetAabb().Size.Length();
    }

    /// <summary>
    /// Builds a skinned instance for one bind-table mesh. Returns null (with
    /// <paramref name="reason"/>) when the mesh cannot be skinned, so the caller can keep its rigid
    /// fallback for that mesh.
    /// </summary>
    public static PmgSkinnedMeshInstance? TryCreate(
        PmgFile.Mesh mesh,
        PmgBoneTable bones,
        Node3D?[] boneNodes,
        Node3D root,
        bool flipZ,
        Material? material,
        out string reason) {
        reason = "";
        if (mesh?.vertex == null || mesh.vertex.Length == 0) {
            reason = "no vertices";
            return null;
        }
        if (bones == null || bones.Count == 0 || boneNodes == null || boneNodes.Length < bones.Count) {
            reason = "bone rig unavailable";
            return null;
        }
        if (!mesh.HasBindTable) {
            reason = $"no decoded bind table ({mesh.BindTableReject})";
            return null;
        }
        if (mesh.triangle == null || mesh.triangle.Length < 3) {
            reason = "no triangles";
            return null;
        }

        try {
            return new PmgSkinnedMeshInstance(mesh, bones, boneNodes, root, flipZ, material);
        } catch (Exception e) {
            reason = e.Message;
            return null;
        }
    }

    /// <summary>Requests a rebuild on the next process frame (used after the rig is replaced).</summary>
    public void MarkDirty() => _forceUpdate = true;

    public override void _Process(double delta) {
        if (!GodotObject.IsInstanceValid(_root)) {
            return;
        }

        ComposePose(out bool changed);
        if (!changed && !_forceUpdate) {
            PoseSkipCount++;
            return;
        }

        _forceUpdate = false;
        _skin.ApplyPose(_poseMatrices);
        WritePose();
        PoseUpdateCount++;

        if (TraceEnabled && (PoseUpdateCount <= 2 || PoseUpdateCount % 60 == 0)) {
            GD.Print(
                $"PmgSkinnedMeshInstance '{_root.Name}': pose updates={PoseUpdateCount}, " +
                $"vertices={_skin.VertexCount}, max displacement from bind=" +
                $"{MaxDisplacementFromBind:F4} model units.");
        }
    }

    /// <summary>
    /// Composes each bone's model-space pose matrix from the rig nodes' own transforms (walking up to the
    /// model root, so a node between the bone and the root is included too) and reports whether the pose
    /// changed since the last frame.
    /// </summary>
    void ComposePose(out bool changed) {
        changed = false;
        for (int b = 0; b < _bones.Count; b++) {
            Node3D? node = b < _boneNodes.Length ? _boneNodes[b] : null;
            PmgMat4 matrix = node != null && GodotObject.IsInstanceValid(node)
                ? ToModelMatrix(RelativeToRoot(node), _flipZ)
                : _bindPoseMatrices[b];
            _poseMatrices[b] = matrix;

            int o = b * 12;
            for (int r = 0; r < 3; r++) {
                for (int c = 0; c < 4; c++) {
                    float value = matrix[r, c];
                    if (_lastPose[o + r * 4 + c] != value) {
                        _lastPose[o + r * 4 + c] = value;
                        changed = true;
                    }
                }
            }
        }
    }

    /// <summary>Node transform relative to the model root (includes every intermediate <see cref="Node3D"/>).</summary>
    Transform3D RelativeToRoot(Node3D node) {
        Transform3D transform = node.Transform;
        Node? parent = node.GetParent();
        int guard = 0;
        while (parent != null && !ReferenceEquals(parent, _root) && guard++ < 64) {
            if (parent is Node3D parent3D) {
                transform = parent3D.Transform * transform;
            }
            parent = parent.GetParent();
        }
        return transform;
    }

    /// <summary>
    /// Godot-space transform → PMG <b>model-space</b> matrix. With <paramref name="flipZ"/> the loader
    /// mirrors the model (<c>F = diag(1,1,-1)</c>), so the model-space frame is <c>F · M · F</c>.
    /// </summary>
    internal static PmgMat4 ToModelMatrix(Transform3D t, bool flipZ) {
        Basis basis = t.Basis;
        Vector3 cx = basis.Column0;
        Vector3 cy = basis.Column1;
        Vector3 cz = basis.Column2;
        Vector3 origin = t.Origin;

        // Row-major 3x3 of the Godot basis (column c of the basis = image of basis vector e_c).
        float[] g = {
            cx.X, cy.X, cz.X,
            cx.Y, cy.Y, cz.Y,
            cx.Z, cy.Z, cz.Z,
        };
        float[] s = { 1f, 1f, flipZ ? -1f : 1f };
        float[] o = { origin.X, origin.Y, origin.Z };

        var m = new float[16];
        for (int r = 0; r < 3; r++) {
            for (int c = 0; c < 3; c++) {
                m[r * 4 + c] = g[r * 3 + c] * s[r] * s[c];
            }
            m[r * 4 + 3] = o[r] * s[r];
        }
        m[15] = 1f;
        return PmgMat4.FromRowMajor(m);
    }

    /// <summary>
    /// Publishes the vertex buffers into <see cref="_arrays"/> as <b>packed</b> variants.
    ///
    /// <para>Assigning a plain <c>Vector3[]</c>/<c>int[]</c> to a
    /// <see cref="Godot.Collections.Array"/> slot yields an untyped <c>Array</c>, which Godot accepts
    /// without complaint but then computes a <b>zero mesh AABB</b> for — and a zero AABB makes the
    /// renderer cull the instance, i.e. the models rendered as nothing at all while every vertex,
    /// triangle and bone pose was correct. <see cref="Variant.From(int[])"/> and friends produce the
    /// packed types the surface builder expects.</para>
    /// </summary>
    void SyncArrays() {
        _arrays[(int)Mesh.ArrayType.Vertex] = Variant.From(_vertices);
        _arrays[(int)Mesh.ArrayType.Normal] = Variant.From(_normals);
        _arrays[(int)Mesh.ArrayType.TexUV] = Variant.From(_uvs);
        // 顶点色与蒙皮无关，但每次重建 surface 都要重新发布（Variant.From 拷贝数据）。
        _arrays[(int)Mesh.ArrayType.Color] = Variant.From(_colors);
        if (_indices.Length > 0) {
            _arrays[(int)Mesh.ArrayType.Index] = Variant.From(_indices);
        }
    }

    /// <summary>Copies the skinned result into the <see cref="ArrayMesh"/> (Godot space).</summary>
    void WritePose() {
        float flip = _flipZ ? -1f : 1f;
        float frameMax = 0f;
        for (int v = 0; v < _skin.VertexCount; v++) {
            Vec3 p = _skin.PosedVertices[v];
            _vertices[v] = new Vector3(p.x, p.y, p.z * flip);

            Vec3 n = _skin.PosedNormals[v];
            _normals[v] = new Vector3(n.x, n.y, n.z * flip);

            Vec3 b = _skin.Vertices[v];
            float dx = p.x - b.x, dy = p.y - b.y, dz = p.z - b.z;
            float moved = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (moved > frameMax) {
                frameMax = moved;
            }
            if (moved > MaxDisplacementFromBind) {
                MaxDisplacementFromBind = moved;
            }
        }
        CurrentPoseMaxDisplacement = frameMax;

        if (_arrayMesh.GetSurfaceCount() > 0) {
            _arrayMesh.ClearSurfaces();
        }
        if (_indices.Length > 0) {
            // The packed buffers must be re-published every update: Variant.From copies the data.
            SyncArrays();
            _arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _arrays);
        }

        // A surface that is cleared and re-added every frame keeps a ZERO mesh AABB — Godot does not
        // recompute it on re-add, and the one-time ArrayMesh the old rigid path built did. A zero AABB
        // makes the renderer cull the whole instance, which is what made every mover invisible in the
        // editor while the data (vertices, triangles, bone poses) was perfectly correct. Publish the
        // real bounds on the instance instead; the mesh is CPU-deformed, so the engine cannot derive
        // them anyway.
        CustomAabb = ComputeBounds();
    }

    /// <summary>Bounds of the current pose, in the instance's local space, with a small margin.</summary>
    Aabb ComputeBounds() {
        if (_vertices.Length == 0) {
            return new Aabb(new Vector3(-0.5f, -0.5f, -0.5f), Vector3.One);
        }

        Vector3 min = _vertices[0];
        Vector3 max = _vertices[0];
        for (int v = 1; v < _vertices.Length; v++) {
            Vector3 point = _vertices[v];
            if (float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z)) {
                min = min.Min(point);
                max = max.Max(point);
            }
        }

        Vector3 margin = Vector3.One * 0.05f;
        return new Aabb(min - margin, (max - min) + margin * 2f);
    }
}
